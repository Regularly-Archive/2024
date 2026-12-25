using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Storage.Usage;

/// <summary>
/// SQLite token 用量存储（usage-statistics-design.md §4/§6）。
/// 与 sessions / projects 共用 insighta.db（WAL，Cache=Private，默认 30s busy timeout）。
/// 写 DateTime.UtcNow 定长 "O"，读 DateTime.Parse 回实体层 DateTime（同 sessions 表纪律）。
/// </summary>
public sealed class SqliteTokenUsageStore : ITokenUsageStore
{
    private readonly string _connectionString;
    private readonly ILogger? _logger;

    public SqliteTokenUsageStore(string databasePath, ILogger? logger = null)
    {
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Cache = SqliteCacheMode.Private,
        }.ToString();
        _logger = logger;
        EnsureSchema();
    }

    public async Task AppendAsync(TokenUsageRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO token_usages (
                id, session_id, project_id, model, input_tokens, output_tokens,
                cache_hit_tokens, rounds, duration_ms, status, source, created_at)
            VALUES (
                $id, $sessionId, $projectId, $model, $inputTokens, $outputTokens,
                $cacheHitTokens, $rounds, $durationMs, $status, $source, $createdAt);
            """;
        command.Parameters.AddWithValue("$id", record.Id);
        command.Parameters.AddWithValue("$sessionId", record.SessionId);
        command.Parameters.AddWithValue("$projectId", (object?)record.ProjectId ?? DBNull.Value);
        command.Parameters.AddWithValue("$model", record.Model);
        command.Parameters.AddWithValue("$inputTokens", record.InputTokens);
        command.Parameters.AddWithValue("$outputTokens", record.OutputTokens);
        command.Parameters.AddWithValue("$cacheHitTokens", record.CacheHitTokens);
        command.Parameters.AddWithValue("$rounds", record.Rounds);
        command.Parameters.AddWithValue("$durationMs", record.DurationMs);
        command.Parameters.AddWithValue("$status", record.Status);
        command.Parameters.AddWithValue("$source", record.Source);
        command.Parameters.AddWithValue("$createdAt", record.CreatedAt.ToString("O", CultureInfo.InvariantCulture));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<TokenUsageSummary> SummaryAsync(
        DateTime from,
        DateTime to,
        string? bucket = null,
        string? projectId = null,
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        var series = bucket is not null
            ? await QuerySeriesAsync(from, to, bucket, projectId, sessionId, cancellationToken)
            : null;

        // totals 由 series 求和得出（非独立 SQL）——从结构上保证 Σseries == totals 自洽断言。
        long input = 0, output = 0, cacheHit = 0;
        int turns = 0, rounds = 0;
        if (series is not null)
        {
            foreach (var b in series)
            {
                input += b.InputTokens;
                output += b.OutputTokens;
                cacheHit += b.CacheHitTokens;
                turns += b.Turns;
                rounds += b.Rounds;
            }
        }
        else
        {
            var totals = await QueryTotalsAsync(from, to, projectId, sessionId, cancellationToken);
            input = totals.InputTokens;
            output = totals.OutputTokens;
            cacheHit = totals.CacheHitTokens;
            turns = totals.Turns;
            rounds = totals.Rounds;
        }

        return new TokenUsageSummary(from, to,
            new TokenUsageTotals(input, output, cacheHit, turns, rounds), series);
    }

    public async Task<IReadOnlyList<TokenUsageTopItem>> TopAsync(
        string dimension,
        DateTime from,
        DateTime to,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        // join 列统一别名为 join_title / join_model / join_hit：session 带出 title + 行快照 model，
        // project 把 name 放 join_title（命令层按维度取名），读取用 GetOrdinal 不依赖列序。
        // join_hit = 关联表的 id 是否命中（LEFT JOIN miss → 0）。显式判据，不再从 model 是否为 null 反推。
        // join_model 用 MIN(CASE source='turn')：model 不在 GROUP BY，裸列会让跨 /model 切换的会话取任意行，
        // MIN 保证确定；v1.1 起 MIN 只看 turn 行——辅助行（summary/vision）的模型标签不得代表主模型快照。
        var (column, joinSql, extraCols, extraGroup, joinTable) = dimension switch
        {
            "session" => ("session_id",
                "LEFT JOIN sessions s ON s.id = t.session_id",
                ", s.title AS join_title, MIN(CASE WHEN t.source = 'turn' THEN t.model END) AS join_model, (s.id IS NOT NULL) AS join_hit",
                ", s.title", "sessions"),
            "model" => ("model", "", ", NULL AS join_title, NULL AS join_model, 0 AS join_hit",
                "", (string?)null),
            "project" => ("project_id",
                "LEFT JOIN projects p ON p.id = t.project_id",
                ", p.name AS join_title, NULL AS join_model, (p.id IS NOT NULL) AS join_hit",
                ", p.name", "projects"),
            _ => throw new ArgumentException($"Unsupported dimension '{dimension}'.", nameof(dimension))
        };

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        // 缺 join 表（临时库 / 旧库只有 token_usages）时降级为无 join：key 分组照常，
        // title/projectName 为 null；model 仍来自行快照（t.model 同样取 MIN，与正常路径口径一致）；
        // join_hit 恒 0（无表可关联）。joinTable 置 null：降级后的 deleted 恒 false（无表可关联 ≠ 已删除）。
        // join_model 列对 project 维度是死列（命令层只取 join_title），仅为 SELECT 形状统一。
        if (joinTable is not null && !await TableExistsAsync(connection, joinTable, cancellationToken))
        {
            joinSql = "";
            extraCols = ", NULL AS join_title, MIN(CASE WHEN t.source = 'turn' THEN t.model END) AS join_model, 0 AS join_hit";
            extraGroup = "";
            joinTable = null;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT t.{column} AS k,
                   COALESCE(SUM(t.input_tokens), 0) AS input,
                   COALESCE(SUM(t.output_tokens), 0) AS output,
                   COALESCE(SUM(t.cache_hit_tokens), 0) AS cache,
                   -- D9 口径：tokens 含全部 source（真实花费），turns/rounds 只数 turn 行
                   COUNT(CASE WHEN t.source = 'turn' THEN 1 END) AS turns
                   {extraCols}
            FROM token_usages t
            {joinSql}
            WHERE t.created_at >= $from AND t.created_at <= $to
            GROUP BY t.{column}{extraGroup}
            ORDER BY (SUM(t.input_tokens) + SUM(t.output_tokens)) DESC, k ASC
            LIMIT $limit;
            """;
        BindRange(command, from, to, null, null);
        command.Parameters.AddWithValue("$limit", limit);

        var items = new List<TokenUsageTopItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ordKey = reader.GetOrdinal("k");
        var ordInput = reader.GetOrdinal("input");
        var ordOutput = reader.GetOrdinal("output");
        var ordCache = reader.GetOrdinal("cache");
        var ordTurns = reader.GetOrdinal("turns");
        var ordTitle = reader.GetOrdinal("join_title");
        var ordModel = reader.GetOrdinal("join_model");
        var ordHit = reader.GetOrdinal("join_hit");
        while (await reader.ReadAsync(cancellationToken))
        {
            // project_id 为 NULL 时归「无项目」组（空字符串稳定展示）。
            var key = reader.IsDBNull(ordKey) ? "" : reader.GetString(ordKey);
            var title = reader.IsDBNull(ordTitle) ? null : reader.GetString(ordTitle);
            var model = reader.IsDBNull(ordModel) ? null : reader.GetString(ordModel);
            // Deleted：join 表存在但本次 LEFT JOIN 未命中（会话/项目已被删除）——
            // 与「降级无 join 表」区分开，后者 join_hit 恒 0 但不算 deleted（见 ITokenUsageStore 注释）。
            var joinHit = reader.GetInt64(ordHit) != 0;
            var deleted = joinTable is not null && !joinHit;
            items.Add(new TokenUsageTopItem(key,
                reader.GetInt64(ordInput), reader.GetInt64(ordOutput),
                reader.GetInt64(ordCache), reader.GetInt32(ordTurns),
                Title: dimension == "session" ? title : null,
                Model: dimension == "session" ? model : null,
                ProjectName: dimension == "project" ? title : null,
                Deleted: deleted));
        }
        return items;
    }

    public async Task<IReadOnlyList<TokenUsageSourceItem>> SourcesAsync(
        DateTime from,
        DateTime to,
        string? projectId = null,
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT source, COALESCE(SUM(input_tokens), 0) + COALESCE(SUM(output_tokens), 0) AS tokens
            FROM token_usages
            {{WHERE_CLAUSE}}
            GROUP BY source
            ORDER BY tokens DESC, source ASC
            """.Replace("{{WHERE_CLAUSE}}", RangeWhere(projectId, sessionId));
        BindRange(command, from, to, projectId, sessionId);

        var items = new List<TokenUsageSourceItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new TokenUsageSourceItem(
                reader.GetString(0),
                reader.GetInt64(1)));
        }
        return items;
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        command.Parameters.AddWithValue("$name", table);
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    private async Task<TokenUsageTotals> QueryTotalsAsync(
        DateTime from, DateTime to, string? projectId, string? sessionId, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(input_tokens), 0), COALESCE(SUM(output_tokens), 0),
                   COALESCE(SUM(cache_hit_tokens), 0),
                   COUNT(CASE WHEN source = 'turn' THEN 1 END),
                   COALESCE(SUM(CASE WHEN source = 'turn' THEN rounds END), 0)
            FROM token_usages
            {{WHERE_CLAUSE}}
            """.Replace("{{WHERE_CLAUSE}}", RangeWhere(projectId, sessionId));
        BindRange(command, from, to, projectId, sessionId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new TokenUsageTotals(
            reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.GetInt32(3), reader.GetInt32(4));
    }

    private async Task<IReadOnlyList<TokenUsageBucket>> QuerySeriesAsync(
        DateTime from, DateTime to, string bucket,
        string? projectId, string? sessionId, CancellationToken ct)
    {
        // UTC "O" 定长。分桶只读到分钟/日期，避免 SQLite 时间函数把 7 位小数舍入到下一秒。
        // 三处共用同一表达式，WHERE 仍按原始时间戳比较，保留 tick 精度并使用索引。
        var stepSql = bucket switch
        {
            "15min" => "datetime(b, '+15 minutes')",
            "1h" => "datetime(b, '+1 hour')",
            "1d" => "datetime(b, '+1 day')",
            "1w" => "datetime(b, '+7 days')",
            "1mo" => "datetime(b, '+1 month')",
            _ => throw new ArgumentException($"Unsupported bucket '{bucket}'.", nameof(bucket))
        };

        string BucketOf(string value) => bucket switch
        {
            "15min" => $"substr({value}, 1, 10) || ' ' || substr({value}, 12, 3) || printf('%02d:00', CAST(substr({value}, 15, 2) AS INTEGER) / 15 * 15)",
            "1h" => $"substr({value}, 1, 10) || ' ' || substr({value}, 12, 2) || ':00:00'",
            "1d" => $"datetime(substr({value}, 1, 10))",
            "1w" => $"datetime(substr({value}, 1, 10), '-6 days', 'weekday 1')",
            "1mo" => $"datetime(substr({value}, 1, 10), 'start of month')",
            _ => throw new ArgumentException($"Unsupported bucket '{bucket}'.", nameof(bucket))
        };

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // 桶序列由 from/to 决定（不由首行/末行决定）；行侧必须保留 [from,to] 过滤（过滤先行）。
        var bucketExpr = BucketOf("created_at");
        command.CommandText = $$"""
            WITH RECURSIVE bounds(lo, hi) AS (
              SELECT {{BucketOf("$from")}}, {{BucketOf("$to")}}
            ),
            buckets(b) AS (
              SELECT lo FROM bounds
              UNION ALL
              SELECT {{stepSql}} FROM buckets, bounds WHERE {{stepSql}} <= bounds.hi
            ),
            agg AS (
              SELECT {{bucketExpr}} AS b,
                     COALESCE(SUM(input_tokens), 0) AS input,
                     COALESCE(SUM(output_tokens), 0) AS output,
                     COALESCE(SUM(cache_hit_tokens), 0) AS cache_hit,
                     -- D9 口径：桶内 tokens 含全部 source，turns/rounds 只数 turn 行
                     COUNT(CASE WHEN source = 'turn' THEN 1 END) AS turns,
                     COALESCE(SUM(CASE WHEN source = 'turn' THEN rounds END), 0) AS rounds
              FROM token_usages
              {{RangeWhere(projectId, sessionId)}}
              GROUP BY {{bucketExpr}}
            )
            SELECT buckets.b,
                   COALESCE(agg.input, 0), COALESCE(agg.output, 0),
                   COALESCE(agg.cache_hit, 0), COALESCE(agg.turns, 0), COALESCE(agg.rounds, 0),
                   {{stepSql}} AS next_bucket
            FROM buckets LEFT JOIN agg USING (b)
            ORDER BY buckets.b ASC;
            """;
        BindRange(command, from, to, projectId, sessionId);

        static DateTime ParseBucket(string value) => DateTime.ParseExact(value, "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        var results = new List<TokenUsageBucket>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var bucketStartUtc = ParseBucket(reader.GetString(0));
            // 闭区间：to 恰为桶起点时，保留命中该时刻的行；不额外输出空的零宽尾桶。
            // 空判据是五指标全零而非仅 tokens：v1.1 起纯辅助桶（summary/vision）turns=0 但有真实花费，
            // 按 turns 裁会破坏 Σseries == totals；而 usage 缺失记 0 的 turn 行（D4 已知缺口）若只看
            // tokens 全零，恰逢 to 边界会被裁掉并因 totals 派生自 series 而从报表双重消失（少报）。
            if (bucketStartUtc == to && from < to
                && reader.GetInt64(1) == 0 && reader.GetInt64(2) == 0 && reader.GetInt64(3) == 0
                && reader.GetInt32(4) == 0 && reader.GetInt32(5) == 0)
                continue;

            // 最后一个桶可能超出 SQLite 日期上界，此时直接裁剪到 to。
            var bucketEndUtc = reader.IsDBNull(6) ? to : ParseBucket(reader.GetString(6));

            // 首尾桶展示区间裁剪到 [from, to]，中间桶保持完整桶边界（§6.1）。
            var displayStart = bucketStartUtc < from ? from : bucketStartUtc;
            var displayEnd = bucketEndUtc > to ? to : bucketEndUtc;
            results.Add(new TokenUsageBucket(displayStart, displayEnd,
                reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                reader.GetInt32(4), reader.GetInt32(5)));
        }
        return results;
    }

    private static string RangeWhere(string? projectId, string? sessionId)
    {
        var sql = " WHERE created_at >= $from AND created_at <= $to";
        if (projectId is not null) sql += " AND project_id = $projectId";
        if (sessionId is not null) sql += " AND session_id = $sessionId";
        return sql;
    }

    private static void BindRange(
        SqliteCommand command, DateTime from, DateTime to,
        string? projectId, string? sessionId)
    {
        command.Parameters.AddWithValue("$from", from.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", to.ToString("O", CultureInfo.InvariantCulture));
        if (projectId is not null) command.Parameters.AddWithValue("$projectId", projectId);
        if (sessionId is not null) command.Parameters.AddWithValue("$sessionId", sessionId);
    }

    private void EnsureSchema()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode = WAL;";
            var mode = pragma.ExecuteScalar() as string;
            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
                _logger?.LogWarning("SQLite journal_mode is {Mode}, expected wal; concurrency falls back to rollback journal", mode);
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS token_usages (
                id               TEXT PRIMARY KEY,
                session_id       TEXT NOT NULL,
                project_id       TEXT,
                model            TEXT NOT NULL,
                input_tokens     INTEGER NOT NULL,
                output_tokens    INTEGER NOT NULL,
                cache_hit_tokens INTEGER NOT NULL,
                rounds           INTEGER NOT NULL,
                duration_ms      INTEGER NOT NULL,
                status           TEXT NOT NULL,
                source           TEXT NOT NULL,
                created_at       TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_token_usages_created  ON token_usages(created_at);
            CREATE INDEX IF NOT EXISTS idx_token_usages_session  ON token_usages(session_id, created_at);
            CREATE INDEX IF NOT EXISTS idx_token_usages_project  ON token_usages(project_id, created_at);
            """;
        command.ExecuteNonQuery();
    }
}
