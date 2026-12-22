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
        int turns = 0, llmCalls = 0;
        if (series is not null)
        {
            foreach (var b in series)
            {
                input += b.InputTokens;
                output += b.OutputTokens;
                cacheHit += b.CacheHitTokens;
                turns += b.Turns;
                llmCalls += b.LlmCalls;
            }
        }
        else
        {
            var totals = await QueryTotalsAsync(from, to, projectId, sessionId, cancellationToken);
            input = totals.InputTokens;
            output = totals.OutputTokens;
            cacheHit = totals.CacheHitTokens;
            turns = totals.Turns;
            llmCalls = totals.LlmCalls;
        }

        return new TokenUsageSummary(from, to,
            new TokenUsageTotals(input, output, cacheHit, turns, llmCalls), series);
    }

    public async Task<IReadOnlyList<TokenUsageTopItem>> TopAsync(
        string dimension,
        DateTime from,
        DateTime to,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        var (column, joinSql, extraCols, extraGroup, joinTable) = dimension switch
        {
            "session" => ("session_id",
                "LEFT JOIN sessions s ON s.id = t.session_id",
                ", s.title, CASE WHEN s.provider IS NULL OR s.provider = '' THEN s.model ELSE s.provider || '/' || s.model END",
                ", s.title, s.provider, s.model", "sessions"),
            "model" => ("model", "", ", NULL, NULL", "", (string?)null),
            "project" => ("project_id",
                "LEFT JOIN projects p ON p.id = t.project_id",
                ", p.name, NULL", ", p.name", "projects"),
            _ => throw new ArgumentException($"Unsupported dimension '{dimension}'.", nameof(dimension))
        };

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        // 缺 join 表（临时库 / 旧库只有 token_usages）时降级为无 join：key 分组照常，title/model/name 为 null。
        if (joinTable is not null && !await TableExistsAsync(connection, joinTable, cancellationToken))
        {
            joinSql = "";
            extraCols = ", NULL, NULL";
            extraGroup = "";
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT t.{column} AS k,
                   COALESCE(SUM(t.input_tokens), 0), COALESCE(SUM(t.output_tokens), 0),
                   COALESCE(SUM(t.cache_hit_tokens), 0), COUNT(*)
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
        while (await reader.ReadAsync(cancellationToken))
        {
            // project_id 为 NULL 时归「无项目」组（空字符串稳定展示）。
            var key = reader.IsDBNull(0) ? "" : reader.GetString(0);
            var title = reader.IsDBNull(5) ? null : reader.GetString(5);
            var model = reader.IsDBNull(6) ? null : reader.GetString(6);
            items.Add(new TokenUsageTopItem(key,
                reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt32(4),
                Title: dimension == "session" ? title : null,
                Model: dimension == "session" ? model : null,
                ProjectName: dimension == "project" ? title : null));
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
                   COALESCE(SUM(cache_hit_tokens), 0), COUNT(*), COALESCE(SUM(rounds), 0)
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
        // 全部按 UTC 对齐：created_at 为 UTC "O" 字符串，strftime('%s', ...) 得 UTC epoch 秒。
        // 不用 unixepoch()（3.38+ 才有）；不用本地时区，桶边界/返回区间均为 UTC。
        var utcDate = "date(created_at)";
        var (bucketExpr, stepSql, toBucketExpr, fromBucketExpr) = bucket switch
        {
            "15min" or "1h" => MakeFixedBucket(bucket == "15min" ? 900 : 3600),
            "1d" => (utcDate, "date(b, '+1 day')", "date($toBucket)", "date($from)"),
            "1w" => (
                $"date({utcDate}, '-' || ((CAST(strftime('%w', {utcDate}) AS INT) + 6) % 7) || ' days')",
                "date(b, '+7 days')",
                $"date(date($toBucket), '-' || ((CAST(strftime('%w', $toBucket) AS INT) + 6) % 7) || ' days')",
                $"date(date($from), '-' || ((CAST(strftime('%w', $from) AS INT) + 6) % 7) || ' days')"),
            "1mo" => ($"date({utcDate}, 'start of month')", "date(b, '+1 month')",
                      "date($toBucket, 'start of month')", "date($from, 'start of month')"),
            _ => throw new ArgumentException($"Unsupported bucket '{bucket}'.", nameof(bucket))
        };

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // 桶序列由 from/to 决定（不由首行/末行决定）；行侧必须保留 [from,to] 过滤（过滤先行）。
        // 固定桶 b 为 UTC 秒刻度整数字符串；日历桶 b 为 YYYY-MM-DD 日期字符串。
        var isFixed = bucket is "15min" or "1h";
        command.CommandText = $$"""
            WITH RECURSIVE bounds(lo, hi) AS (
              SELECT {{fromBucketExpr}}, {{toBucketExpr}}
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
                     COUNT(*) AS turns,
                     COALESCE(SUM(rounds), 0) AS calls
              FROM token_usages
              {{RangeWhere(projectId, sessionId)}}
              GROUP BY {{bucketExpr}}
            )
            SELECT buckets.b,
                   COALESCE(agg.input, 0), COALESCE(agg.output, 0),
                   COALESCE(agg.cache_hit, 0), COALESCE(agg.turns, 0), COALESCE(agg.calls, 0)
            FROM buckets LEFT JOIN agg ON agg.b = buckets.b
            ORDER BY buckets.b ASC;
            """;
        BindRange(command, from, to, projectId, sessionId);
        // 闭区间 [from,to]：桶序列的 hi 用 to-1tick，避免 to 正好落在桶起点时多生成一个仅含边界瞬间的空桶；
        // 行过滤仍用原始 $to（含端点），两者不冲突。
        command.Parameters.AddWithValue("$toBucket", to.AddTicks(-1).ToString("O", CultureInfo.InvariantCulture));

        var results = new List<TokenUsageBucket>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            DateTime bucketStartUtc, bucketEndUtc;
            if (isFixed)
            {
                // strftime('%s') 返回 UTC epoch 秒（字符串整数）。
                var epochSeconds = long.Parse(reader.GetString(0), CultureInfo.InvariantCulture);
                bucketStartUtc = DateTimeOffset.FromUnixTimeSeconds(epochSeconds).UtcDateTime;
                bucketEndUtc = bucketStartUtc.AddSeconds(bucket == "15min" ? 900 : 3600);
            }
            else
            {
                // 日历桶 key 为 UTC 日期字符串 YYYY-MM-DD，按 UTC（offset=0）构造。
                var utcDateOnly = DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var utcStart = new DateTimeOffset(utcDateOnly.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                bucketStartUtc = utcStart.UtcDateTime;
                bucketEndUtc = bucket switch
                {
                    "1d" => utcStart.AddDays(1).UtcDateTime,
                    "1w" => utcStart.AddDays(7).UtcDateTime,
                    "1mo" => utcStart.AddMonths(1).UtcDateTime,
                    _ => throw new InvalidOperationException()
                };
            }

            // 首尾桶展示区间裁剪到 [from, to]，中间桶保持完整桶边界（§6.1）。
            var displayStart = bucketStartUtc < from ? from : bucketStartUtc;
            var displayEnd = bucketEndUtc > to ? to : bucketEndUtc;
            results.Add(new TokenUsageBucket(displayStart, displayEnd,
                reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                reader.GetInt32(4), reader.GetInt32(5)));
        }
        return results;
    }

    /// <summary>固定桶：strftime('%s') 得 UTC epoch 秒，整除桶长；SQL 兼容 3.35 以下。</summary>
    private static (string BucketExpr, string StepSql, string ToBucketExpr, string FromBucketExpr) MakeFixedBucket(
        int seconds)
    {
        var tick = $"CAST(strftime('%s', created_at) AS INTEGER) / {seconds} * {seconds}";
        return (tick, $"b + {seconds}",
            $"CAST(strftime('%s', $toBucket) AS INTEGER) / {seconds} * {seconds}",
            $"CAST(strftime('%s', $from) AS INTEGER) / {seconds} * {seconds}");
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
