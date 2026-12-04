using InsightaAI.Agent.Common;
using System.Globalization;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Storage.Projects;

/// <summary>
/// SQLite 项目注册表（session-storage-sqlite-design §6.2）。
/// path_key 唯一键：Windows 折叠小写（对齐 PathNormalizer.Matches 的 OrdinalIgnoreCase），
/// 非 Windows 保留原样（Ordinal）——与 JsonProjectStore 的分平台比较语义一致。
/// JsonProjectStore 语义逐条对齐：Resolve id/path 双匹配、Upsert 命中刷新 updatedAt、
/// Move 冲突抛 InvalidOperationException、Remove 返回是否命中。
/// </summary>
public class SqliteProjectStore : IProjectStore
{
    private readonly string _connectionString;
    private readonly ILogger? _logger;

    public SqliteProjectStore(string databasePath, ILogger? logger = null)
    {
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Cache = SqliteCacheMode.Private,
        }.ToString();
        _logger = logger;
        EnsureSchema();
    }

    /// <summary>
    /// 迁移原语：按给定记录整行写入（保留源 id 与时间戳）。仅供 <c>insighta migrate-storage</c> 使用；
    /// 运行路径仍走 UpsertAsync（按 path 定位、自动生成 id）。path_key 撞其他行的约束失败不在此处理，
    /// 由调用方转译（跳过并计数）。
    /// </summary>
    public async Task ImportAsync(ProjectRecord record, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO projects (id, name, path, path_key, created_at, updated_at)
            VALUES ($id, $name, $path, $pathKey, $createdAt, $updatedAt)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name, path = excluded.path, path_key = excluded.path_key,
                created_at = excluded.created_at, updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$id", record.Id);
        command.Parameters.AddWithValue("$name", (object?)record.Name ?? DBNull.Value);
        command.Parameters.AddWithValue("$path", record.Path);
        command.Parameters.AddWithValue("$pathKey", ToPathKey(record.Path));
        command.Parameters.AddWithValue("$createdAt", ToStorage(record.CreatedAt));
        command.Parameters.AddWithValue("$updatedAt", ToStorage(record.UpdatedAt));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<ProjectRecord>> ListAsync(CancellationToken ct = default)
    {
        var rows = await QueryAsync("SELECT * FROM projects ORDER BY updated_at DESC, id", ct);
        return rows;
    }

    public async Task<ProjectRecord?> ResolveAsync(string idOrPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idOrPath))
        {
            return null;
        }

        var key = idOrPath.Trim().ToLowerInvariant();
        if (ProjectIdPattern.IsMatch(key))
        {
            var byId = await FindByIdAsync(key, ct);
            if (byId != null)
            {
                return byId;
            }
        }

        var normalized = PathNormalizer.Normalize(idOrPath);
        var rows = await QueryAsync(
            "SELECT * FROM projects WHERE path_key = $pathKey LIMIT 1",
            ct, p => p.AddWithValue("$pathKey", ToPathKey(normalized)));
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<ProjectRecord> UpsertAsync(string path, CancellationToken ct = default)
    {
        var normalized = PathNormalizer.Normalize(path);
        var pathKey = ToPathKey(normalized);

        var existing = await FindByPathKeyAsync(pathKey, ct);
        if (existing != null)
        {
            var touched = existing with { UpdatedAt = DateTime.UtcNow };
            await UpsertRowAsync(touched, ct);
            return touched;
        }

        var now = DateTime.UtcNow;
        var created = new ProjectRecord
        {
            Id = await NewIdAsync(ct),
            Path = normalized,
            Name = Path.GetFileName(normalized) is { Length: > 0 } leaf ? leaf : normalized,
            CreatedAt = now,
            UpdatedAt = now,
        };
        try
        {
            await UpsertRowAsync(created, ct);
        }
        catch (SqliteException ex) when (IsUniqueViolation(ex))
        {
            // check-then-write 竞态（pi M2）：窗口期内其他写者已注册同 path_key。
            // 对齐 JsonProjectStore 串行语义——后写者变为命中刷新，而非裸 SqliteException。
            var winner = await FindByPathKeyAsync(pathKey, ct);
            if (winner == null)
            {
                throw;
            }

            var touched = winner with { UpdatedAt = DateTime.UtcNow };
            await UpsertRowAsync(touched, ct);
            return touched;
        }
        return created;
    }

    public async Task TouchAsync(string id, CancellationToken ct = default)
    {
        var existing = await FindByIdAsync(id, ct);
        if (existing == null)
        {
            return;
        }

        await UpsertRowAsync(existing with { UpdatedAt = DateTime.UtcNow }, ct);
    }

    public async Task<ProjectRecord?> RenameAsync(string id, string? name, CancellationToken ct = default)
    {
        var existing = await FindByIdAsync(id, ct);
        if (existing == null)
        {
            return null;
        }

        var updated = existing with { Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim() };
        await UpsertRowAsync(updated, ct);
        return updated;
    }

    public async Task<ProjectRecord?> MoveAsync(string id, string newPath, CancellationToken ct = default)
    {
        var normalized = PathNormalizer.Normalize(newPath);
        var existing = await FindByIdAsync(id, ct);
        if (existing == null)
        {
            return null;
        }

        var occupant = await FindByPathKeyAsync(ToPathKey(normalized), ct);
        if (occupant != null && !string.Equals(occupant.Id, id, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.InvariantCulture, "Path already registered by project {0}: {1}", occupant.Id, normalized));
        }

        var moved = existing with { Path = normalized, UpdatedAt = DateTime.UtcNow };
        try
        {
            await UpsertRowAsync(moved, ct);
        }
        catch (SqliteException ex) when (IsUniqueViolation(ex))
        {
            // 窗口期内 path 被其他项目占用——转译为契约异常（ProjectCommand 只 catch InvalidOperationException）。
            throw new InvalidOperationException(
                string.Format(CultureInfo.InvariantCulture, "Path already registered by another project: {0}", normalized), ex);
        }
        return moved;
    }

    public async Task<bool> RemoveAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM projects WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        var affected = await command.ExecuteNonQueryAsync(ct);
        return affected > 0;
    }

    // --- 私有方法 ---

    private static readonly System.Text.RegularExpressions.Regex ProjectIdPattern =
        new("^[0-9a-f]{12}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// path_key：Windows 折叠小写（OrdinalIgnoreCase 唯一性），非 Windows 保留原样（Ordinal）——
    /// 与 <see cref="PathNormalizer.Matches"/> 的分平台比较语义一致（pi M3）。
    /// </summary>
    private static string ToPathKey(string normalizedPath) =>
        OperatingSystem.IsWindows() ? normalizedPath.ToLowerInvariant() : normalizedPath;

    /// <summary>SQLITE_CONSTRAINT（unique 冲突），M2 竞态转译的判定基础。</summary>
    private static bool IsUniqueViolation(SqliteException ex) => ex.SqliteErrorCode == 19;

    /// <summary>存储层定长 "O"；Kind 纪律与 SqliteSessionStore 相同。</summary>
    private static string ToStorage(DateTime value) =>
        (value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime()).ToString("O");

    // AdjustToUniversal 保 Kind=Utc（JSONL 往返同为 UTC 语义，Kind 纪律设计 §4.2）
    private static DateTime FromStorage(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

    private static ProjectRecord MapRecord(SqliteDataReader reader)
    {
        var ordinal = (string name) => reader.GetOrdinal(name);
        return new ProjectRecord
        {
            Id = reader.GetString(ordinal("id")),
            Path = reader.GetString(ordinal("path")),
            Name = reader.IsDBNull(ordinal("name")) ? null : reader.GetString(ordinal("name")),
            CreatedAt = FromStorage(reader.GetString(ordinal("created_at"))),
            UpdatedAt = FromStorage(reader.GetString(ordinal("updated_at"))),
        };
    }

    private Task<ProjectRecord?> FindByIdAsync(string id, CancellationToken ct) =>
        QueryFirstAsync("SELECT * FROM projects WHERE id = $id LIMIT 1", ct, p => p.AddWithValue("$id", id));

    private Task<ProjectRecord?> FindByPathKeyAsync(string pathKey, CancellationToken ct) =>
        QueryFirstAsync("SELECT * FROM projects WHERE path_key = $pathKey LIMIT 1", ct, p => p.AddWithValue("$pathKey", pathKey));

    private async Task UpsertRowAsync(ProjectRecord record, CancellationToken ct)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO projects (id, name, path, path_key, created_at, updated_at)
            VALUES ($id, $name, $path, $pathKey, $createdAt, $updatedAt)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                path = excluded.path,
                path_key = excluded.path_key,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$id", record.Id);
        command.Parameters.AddWithValue("$name", (object?)record.Name ?? DBNull.Value);
        command.Parameters.AddWithValue("$path", record.Path);
        command.Parameters.AddWithValue("$pathKey", ToPathKey(record.Path));
        command.Parameters.AddWithValue("$createdAt", ToStorage(record.CreatedAt));
        command.Parameters.AddWithValue("$updatedAt", ToStorage(record.UpdatedAt));
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<string> NewIdAsync(CancellationToken ct)
    {
        string id;
        do
        {
            id = Guid.NewGuid().ToString("N")[..12];
        }
        while (await FindByIdAsync(id, ct) != null);
        return id;
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private async Task<ProjectRecord?> QueryFirstAsync(string sql, CancellationToken ct, Action<SqliteParameterCollection> bind)
    {
        var rows = await QueryAsync(sql, ct, bind);
        return rows.Count == 0 ? null : rows[0];
    }

    private async Task<List<ProjectRecord>> QueryAsync(string sql, CancellationToken ct, Action<SqliteParameterCollection>? bind = null)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        bind?.Invoke(command.Parameters);
        var results = new List<ProjectRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync())
        {
            results.Add(MapRecord(reader));
        }
        return results;
    }

    private static string? ExecuteScalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }

    private void EnsureSchema()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        // WAL 是库级持久属性（db 文件头），设一次后续连接自动继承。
        // pragma 失败不抛错只返回当前模式（pi N2）——读回校验，非 wal 记 Warning。
        var journalMode = ExecuteScalar(connection, "PRAGMA journal_mode = WAL;");
        if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            _logger?.LogWarning("SQLite journal_mode is {Mode}, expected wal; concurrency falls back to rollback journal", journalMode);
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS projects (
                id         TEXT PRIMARY KEY,
                name       TEXT,
                path       TEXT NOT NULL,
                path_key   TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS idx_projects_path_key ON projects(path_key);
            """;
        command.ExecuteNonQuery();
    }
}
