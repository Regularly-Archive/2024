using InsightaAI.Agent.Common;
using System.Text.Json;
using InsightaAI.Agent.Models;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Storage.Sessions;

/// <summary>
/// SQLite 会话索引存储（session-storage-sqlite-design §4）。
/// insighta.db sessions 表；写侧 NULL 归一（parent 空串 → NULL，invocationId 族同规则）+ Kind 纪律
/// （写 DateTime.UtcNow 定长 "O"，读 DateTime.Parse 回实体层 DateTime）。
/// 排序一律 updated_at DESC + id tiebreaker（定长 "O" 字典序 = 时间序）。
/// </summary>
public class SqliteSessionStore : ISessionStore
{
    private readonly string _connectionString;
    private readonly ILogger? _logger;

    public SqliteSessionStore(string databasePath, ILogger? logger = null)
    {
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Cache=Private（默认，不照抄 SqliteMemoryProvider 的 Shared——shared cache 的
        // SQLITE_LOCKED 表级锁不被 busy handler 重试，设计 §4.1）。
        // 写冲突等待依赖 Microsoft.Data.Sqlite 默认 Default Timeout（30s busy 重试，pi N3）。
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Cache = SqliteCacheMode.Private,
        }.ToString();
        _logger = logger;
        EnsureSchema();
    }

    /// <summary>
    /// 迁移原语：按给定记录整行写入（INSERT OR REPLACE），保留源 id 与全部时间戳。
    /// 仅供 <c>insighta migrate-storage</c> 使用——不经 ISessionStore 契约暴露，
    /// 运行路径的 id/时间戳仍由 CreateSessionAsync 生成。
    /// </summary>
    public async Task ImportAsync(SessionRecord session)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sessions (id, title, model, provider, user_id, work_dir, project_id,
                parent_session_id, parent_invocation_id, invocation_id, message_count,
                model_overrides, created_at, updated_at)
            VALUES ($id, $title, $model, $provider, $userId, $workDir, $projectId,
                $parentSessionId, $parentInvocationId, $invocationId, $messageCount,
                $modelOverrides, $createdAt, $updatedAt)
            ON CONFLICT(id) DO UPDATE SET
                title = excluded.title, model = excluded.model, provider = excluded.provider,
                user_id = excluded.user_id, work_dir = excluded.work_dir, project_id = excluded.project_id,
                parent_session_id = excluded.parent_session_id, parent_invocation_id = excluded.parent_invocation_id,
                invocation_id = excluded.invocation_id, message_count = excluded.message_count,
                model_overrides = excluded.model_overrides,
                created_at = excluded.created_at, updated_at = excluded.updated_at;
            """;
        BindSession(command.Parameters, session);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<SessionRecord> CreateSessionAsync(string model, string provider, string? title = null, string? userId = null, string? workDir = null, string? parentSessionId = null, string? parentInvocationId = null, string? invocationId = null, string? projectId = null, ModelSelectionSet? modelOverrides = null)
    {
        var session = new SessionRecord
        {
            Model = model,
            Provider = provider,
            Title = title,
            UserId = userId,
            WorkDir = workDir,
            ProjectId = projectId,
            ParentSessionId = parentSessionId,
            ParentInvocationId = parentInvocationId,
            InvocationId = invocationId,
            ModelOverrides = modelOverrides
        };

        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sessions (id, title, model, provider, user_id, work_dir, project_id,
                parent_session_id, parent_invocation_id, invocation_id, message_count,
                model_overrides, created_at, updated_at)
            VALUES ($id, $title, $model, $provider, $userId, $workDir, $projectId,
                $parentSessionId, $parentInvocationId, $invocationId, $messageCount,
                $modelOverrides, $createdAt, $updatedAt);
            """;
        BindSession(command.Parameters, session);
        await command.ExecuteNonQueryAsync();
        return session;
    }

    public async Task<SessionRecord?> GetSessionAsync(string sessionId)
    {
        var rows = await QueryAsync("SELECT * FROM sessions WHERE id = $id LIMIT 1", p => p.AddWithValue("$id", sessionId));
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<SessionRecord?> GetMainSessionAsync(string sessionId)
    {
        var rows = await QueryAsync(
            "SELECT * FROM sessions WHERE id = $id AND parent_session_id IS NULL LIMIT 1",
            p => p.AddWithValue("$id", sessionId));
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<List<SessionRecord>> GetSessionsAsync(string? userId = null, int offset = 0, int limit = 50)
    {
        var sql = "SELECT * FROM sessions WHERE parent_session_id IS NULL";
        SqliteParameter? userParam = null;
        if (!string.IsNullOrEmpty(userId))
        {
            sql += " AND user_id = $userId";
            userParam = new SqliteParameter("$userId", userId);
        }

        sql += " ORDER BY updated_at DESC, id LIMIT $limit OFFSET $offset";
        return await QueryAsync(sql, p =>
        {
            if (userParam != null)
            {
                p.Add(userParam);
            }
            p.AddWithValue("$limit", limit);
            p.AddWithValue("$offset", offset);
        });
    }

    public async Task<SessionRecord?> GetLastSessionForWorkDirAsync(string workDir)
    {
        // 查询侧归一（写侧 BindSession 已 Normalize）；列声明 COLLATE NOCASE 对齐
        // PathNormalizer.Matches 的 OrdinalIgnoreCase（Windows 路径语义，设计 §4.2 m1 收窄修正）。
        var normalized = PathNormalizer.Normalize(workDir);
        var rows = await QueryAsync(
            """
            SELECT * FROM sessions
            WHERE work_dir = $workDir AND parent_session_id IS NULL
            ORDER BY updated_at DESC, id LIMIT 1
            """,
            p => p.AddWithValue("$workDir", normalized));
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task UpdateSessionAsync(SessionRecord session)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE sessions SET title = $title, model = $model, provider = $provider,
                user_id = $userId, work_dir = $workDir, project_id = $projectId,
                parent_session_id = $parentSessionId, parent_invocation_id = $parentInvocationId,
                invocation_id = $invocationId, message_count = $messageCount,
                model_overrides = $modelOverrides, updated_at = $updatedAt
            WHERE id = $id;
            """;
        BindSession(command.Parameters, session);
        await command.ExecuteNonQueryAsync();
    }

    public async Task UpdateSessionTitleAsync(string sessionId, string title)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE sessions SET title = $title, updated_at = $updatedAt WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$updatedAt", ToStorage(DateTime.UtcNow));
        command.Parameters.AddWithValue("$id", sessionId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeleteSessionAsync(string sessionId)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sessions WHERE id = $id;";
        command.Parameters.AddWithValue("$id", sessionId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task RecordMessagesAppendedAsync(string sessionId, int delta)
    {
        if (delta <= 0)
            return;

        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE sessions SET message_count = message_count + $delta, updated_at = $updatedAt
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$delta", delta);
        command.Parameters.AddWithValue("$updatedAt", ToStorage(DateTime.UtcNow));
        command.Parameters.AddWithValue("$id", sessionId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task RecordMessagesClearedAsync(string sessionId)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE sessions SET message_count = 0, updated_at = $updatedAt WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$updatedAt", ToStorage(DateTime.UtcNow));
        command.Parameters.AddWithValue("$id", sessionId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task RecordMessagesReplacedAsync(string sessionId, int totalCount)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE sessions SET message_count = $total, updated_at = $updatedAt WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$total", totalCount);
        command.Parameters.AddWithValue("$updatedAt", ToStorage(DateTime.UtcNow));
        command.Parameters.AddWithValue("$id", sessionId);
        await command.ExecuteNonQueryAsync();
    }

    // --- 私有方法 ---

    /// <summary>写侧 NULL 归一 + 定长 "O" 时间（设计 §4.2）。WorkDir 写侧归一（对齐 PathNormalizer.Matches 语义）。</summary>
    private static void BindSession(SqliteParameterCollection parameters, SessionRecord session)
    {
        parameters.AddWithValue("$id", session.Id);
        parameters.AddWithValue("$title", (object?)session.Title ?? DBNull.Value);
        parameters.AddWithValue("$model", session.Model);
        parameters.AddWithValue("$provider", session.Provider);
        parameters.AddWithValue("$userId", (object?)session.UserId ?? DBNull.Value);
        parameters.AddWithValue("$workDir", NormalizePath(session.WorkDir));
        parameters.AddWithValue("$projectId", (object?)session.ProjectId ?? DBNull.Value);
        parameters.AddWithValue("$parentSessionId", NormalizeNullable(session.ParentSessionId));
        parameters.AddWithValue("$parentInvocationId", NormalizeNullable(session.ParentInvocationId));
        parameters.AddWithValue("$invocationId", NormalizeNullable(session.InvocationId));
        parameters.AddWithValue("$messageCount", session.MessageCount);
        parameters.AddWithValue("$modelOverrides",
            session.ModelOverrides is null ? DBNull.Value : JsonSerializer.Serialize(session.ModelOverrides, JsonlFileIo.JsonOptions));
        parameters.AddWithValue("$createdAt", ToStorage(session.CreatedAt));
        parameters.AddWithValue("$updatedAt", ToStorage(session.UpdatedAt));
    }

    /// <summary>空串/空白统一写 NULL（parent 过滤走 IS NULL，设计 §4.2 m4）。</summary>
    private static object NormalizeNullable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;

    /// <summary>WorkDir 归一化（剥 \\?\ + GetFullPath + TrimEnd），空值写 NULL。</summary>
    private static object NormalizePath(string? value) =>
        string.IsNullOrWhiteSpace(value) ? DBNull.Value : PathNormalizer.Normalize(value);

    /// <summary>实体层 DateTime → 存储层定长 "O"。Kind 纪律：非 UTC 归一到 UTC。</summary>
    private static string ToStorage(DateTime value) =>
        (value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime()).ToString("O");

    // AdjustToUniversal 保 Kind=Utc（JSONL 往返同为 UTC 语义，Kind 纪律设计 §4.2）
    private static DateTime FromStorage(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

    private static SessionRecord MapRecord(SqliteDataReader reader)
    {
        return new SessionRecord
        {
            Id = reader.GetString(reader.GetOrdinal("id")),
            Title = reader.IsDBNull(reader.GetOrdinal("title")) ? null : reader.GetString(reader.GetOrdinal("title")),
            Model = reader.GetString(reader.GetOrdinal("model")),
            Provider = reader.GetString(reader.GetOrdinal("provider")),
            UserId = reader.IsDBNull(reader.GetOrdinal("user_id")) ? null : reader.GetString(reader.GetOrdinal("user_id")),
            WorkDir = reader.IsDBNull(reader.GetOrdinal("work_dir")) ? null : reader.GetString(reader.GetOrdinal("work_dir")),
            ProjectId = reader.IsDBNull(reader.GetOrdinal("project_id")) ? null : reader.GetString(reader.GetOrdinal("project_id")),
            ParentSessionId = reader.IsDBNull(reader.GetOrdinal("parent_session_id")) ? null : reader.GetString(reader.GetOrdinal("parent_session_id")),
            ParentInvocationId = reader.IsDBNull(reader.GetOrdinal("parent_invocation_id")) ? null : reader.GetString(reader.GetOrdinal("parent_invocation_id")),
            InvocationId = reader.IsDBNull(reader.GetOrdinal("invocation_id")) ? null : reader.GetString(reader.GetOrdinal("invocation_id")),
            MessageCount = reader.GetInt32(reader.GetOrdinal("message_count")),
            ModelOverrides = reader.IsDBNull(reader.GetOrdinal("model_overrides"))
                ? null
                : JsonSerializer.Deserialize<ModelSelectionSet>(reader.GetString(reader.GetOrdinal("model_overrides")), JsonlFileIo.JsonOptions),
            CreatedAt = FromStorage(reader.GetString(reader.GetOrdinal("created_at"))),
            UpdatedAt = FromStorage(reader.GetString(reader.GetOrdinal("updated_at"))),
        };
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private async Task<List<SessionRecord>> QueryAsync(string sql, Action<SqliteParameterCollection> bind)
    {
        await using var connection = await OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command.Parameters);
        var results = new List<SessionRecord>();
        await using var reader = await command.ExecuteReaderAsync();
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

        // 自设 WAL（memory provider 没设，对齐拿不到，设计 §4.1）。WAL 是库级持久属性
        // （db 文件头），设一次后续连接自动继承。pragma 失败不抛错只返回当前模式（pi N2）。
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode = WAL;";
            var mode = pragma.ExecuteScalar() as string;
            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                _logger?.LogWarning("SQLite journal_mode is {Mode}, expected wal; concurrency falls back to rollback journal", mode);
            }
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS sessions (
                id                  TEXT PRIMARY KEY,
                title               TEXT,
                model               TEXT NOT NULL,
                provider            TEXT NOT NULL,
                user_id             TEXT,
                work_dir            TEXT COLLATE NOCASE,
                project_id          TEXT,
                parent_session_id   TEXT,
                parent_invocation_id TEXT,
                invocation_id       TEXT,
                message_count       INTEGER NOT NULL DEFAULT 0,
                model_overrides     TEXT,
                created_at          TEXT NOT NULL,
                updated_at          TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_sessions_updated_at ON sessions(updated_at DESC, id);
            CREATE INDEX IF NOT EXISTS idx_sessions_project    ON sessions(project_id);
            CREATE INDEX IF NOT EXISTS idx_sessions_main       ON sessions(parent_session_id, updated_at DESC);
            """;
        command.ExecuteNonQuery();
    }
}
