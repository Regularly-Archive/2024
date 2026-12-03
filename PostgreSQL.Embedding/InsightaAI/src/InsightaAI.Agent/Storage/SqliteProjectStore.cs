using System.Globalization;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace InsightaAI.Agent.Storage;

/// <summary>
/// SQLite 项目注册表（session-storage-sqlite-design §6.2）。
/// path_key 为小写折叠唯一键（对齐 PathNormalizer.Matches 的 OrdinalIgnoreCase 唯一性）。
/// JsonProjectStore 语义逐条对齐：Resolve id/path 双匹配、Upsert 刷新 updatedAt、
/// Move 冲突抛 InvalidOperationException、Remove 返回是否命中。
/// </summary>
public class SqliteProjectStore : IProjectStore
{
    private readonly string _connectionString;

    public SqliteProjectStore(string databasePath)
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
        EnsureSchema();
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
        await UpsertRowAsync(created, ct);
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
        await UpsertRowAsync(moved, ct);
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

    /// <summary>小写折叠键（m1：对齐 OrdinalIgnoreCase 唯一性，设计 §6.2）。</summary>
    private static string ToPathKey(string normalizedPath) => normalizedPath.ToLowerInvariant();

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

    private void EnsureSchema()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode = WAL;";
            pragma.ExecuteNonQuery();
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
