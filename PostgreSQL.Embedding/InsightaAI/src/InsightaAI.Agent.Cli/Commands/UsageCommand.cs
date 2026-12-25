using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Storage.Usage;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using System.CommandLine;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>
/// usage 命令：desktop 用量视图的唯一数据出口（usage-statistics-design.md §6）。
/// 聚合逻辑全部复用 ITokenUsageStore；命令层只做时间解析、join 投影与输出。
/// </summary>
public sealed class UsageCommand
{
    private const int DefaultLimit = 10;
    private static readonly string[] Buckets = ["15min", "1h", "1d", "1w", "1mo"];
    private static readonly string[] Dimensions = ["session", "model", "project"];

    private static readonly JsonSerializerOptions JsonOutputOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IServiceScopeFactory _scopeFactory;

    public UsageCommand(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public static Command Create(IServiceScopeFactory scopeFactory)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        return new UsageCommand(scopeFactory).CreateCommand();
    }

    private Command CreateCommand()
    {
        var command = new Command("usage", CliStrings.UsageDescription);

        var fromOption = new Option<string?>("--from", CliStrings.UsageFromOption);
        var toOption = new Option<string?>("--to", CliStrings.UsageToOption);
        var bucketOption = new Option<string?>("--bucket", CliStrings.UsageBucketOption);
        var projectOption = new Option<string?>("--project", CliStrings.UsageProjectOption);
        var sessionOption = new Option<string?>("--session", CliStrings.UsageSessionOption);
        var jsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        var byOption = new Option<string?>("--by", CliStrings.UsageByOption);
        var limitOption = new Option<int>("--limit", () => DefaultLimit, CliStrings.UsageLimitOption);

        var summaryCommand = new Command("summary", CliStrings.UsageSummaryDescription);
        summaryCommand.AddOption(fromOption);
        summaryCommand.AddOption(toOption);
        summaryCommand.AddOption(bucketOption);
        summaryCommand.AddOption(projectOption);
        summaryCommand.AddOption(sessionOption);
        summaryCommand.AddOption(jsonOption);
        summaryCommand.SetHandler(async ctx =>
        {
            var (from, to, error) = ResolveRange(
                ctx.ParseResult.GetValueForOption(fromOption),
                ctx.ParseResult.GetValueForOption(toOption));
            if (error is not null)
            {
                ctx.Console.Error.Write(error);
                ctx.ExitCode = 1;
                return;
            }

            var bucket = ctx.ParseResult.GetValueForOption(bucketOption);
            if (bucket is not null && !Buckets.Contains(bucket))
            {
                ctx.Console.Error.Write(CliStrings.Format("UsageInvalidBucket", bucket));
                ctx.ExitCode = 1;
                return;
            }

            ctx.ExitCode = await ExecuteSummaryAsync(
                from, to, bucket,
                ctx.ParseResult.GetValueForOption(projectOption),
                ctx.ParseResult.GetValueForOption(sessionOption),
                ctx.ParseResult.GetValueForOption(jsonOption),
                ctx.Console);
        });

        var topCommand = new Command("top", CliStrings.UsageTopDescription);
        topCommand.AddOption(fromOption);
        topCommand.AddOption(toOption);
        topCommand.AddOption(byOption);
        topCommand.AddOption(limitOption);
        topCommand.AddOption(jsonOption);
        topCommand.SetHandler(async ctx =>
        {
            var (from, to, error) = ResolveRange(
                ctx.ParseResult.GetValueForOption(fromOption),
                ctx.ParseResult.GetValueForOption(toOption));
            if (error is not null)
            {
                ctx.Console.Error.Write(error);
                ctx.ExitCode = 1;
                return;
            }

            var by = ctx.ParseResult.GetValueForOption(byOption);
            if (by is null || !Dimensions.Contains(by))
            {
                ctx.Console.Error.Write(CliStrings.Format("UsageInvalidDimension", by ?? ""));
                ctx.ExitCode = 1;
                return;
            }

            var limit = ctx.ParseResult.GetValueForOption(limitOption);
            if (limit <= 0)
            {
                ctx.Console.Error.Write(CliStrings.UsageInvalidLimit);
                ctx.ExitCode = 1;
                return;
            }

            ctx.ExitCode = await ExecuteTopAsync(
                from, to, by, limit,
                ctx.ParseResult.GetValueForOption(jsonOption),
                ctx.Console);
        });

        var sourcesCommand = new Command("sources", CliStrings.UsageSourcesDescription);
        sourcesCommand.AddOption(fromOption);
        sourcesCommand.AddOption(toOption);
        sourcesCommand.AddOption(projectOption);
        sourcesCommand.AddOption(sessionOption);
        sourcesCommand.AddOption(jsonOption);
        sourcesCommand.SetHandler(async ctx =>
        {
            var (from, to, error) = ResolveRange(
                ctx.ParseResult.GetValueForOption(fromOption),
                ctx.ParseResult.GetValueForOption(toOption));
            if (error is not null)
            {
                ctx.Console.Error.Write(error);
                ctx.ExitCode = 1;
                return;
            }

            ctx.ExitCode = await ExecuteSourcesAsync(
                from, to,
                ctx.ParseResult.GetValueForOption(projectOption),
                ctx.ParseResult.GetValueForOption(sessionOption),
                ctx.ParseResult.GetValueForOption(jsonOption),
                ctx.Console);
        });

        command.AddCommand(summaryCommand);
        command.AddCommand(topCommand);
        command.AddCommand(sourcesCommand);
        return command;
    }

    /// <summary>
    /// 解析 [from,to]：纯日期按 UTC 日界；带偏移 ISO 按自身偏移转 UTC；闭区间。
    /// 缺省 from=当日 UTC 00:00、to=当前 UTC 时刻。
    /// </summary>
    internal static (DateTime From, DateTime To, string? Error) ResolveRange(string? from, string? to)
    {
        var now = DateTime.UtcNow;
        var defaultFrom = new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeKind.Utc);
        if (!TryParseTime(from, defaultFrom, isTo: false, out var parsedFrom))
            return (default(DateTime), default(DateTime), CliStrings.Format("UsageInvalidTimeRange", from ?? ""));
        if (!TryParseTime(to, now, isTo: true, out var parsedTo))
            return (default(DateTime), default(DateTime), CliStrings.Format("UsageInvalidTimeRange", to ?? ""));
        if (parsedFrom > parsedTo)
            return (default(DateTime), default(DateTime), CliStrings.Format("UsageInvalidTimeRange", $"{from} > {to}"));
        return (parsedFrom, parsedTo, null);
    }

    private static bool TryParseTime(string? text, DateTime fallback, bool isTo, out DateTime value)
    {
        value = DateTime.SpecifyKind(fallback, DateTimeKind.Utc);
        if (string.IsNullOrWhiteSpace(text)) return true;
        text = text.Trim();

        // 纯日期 yyyy-MM-dd：from = 当日 00:00:00Z，to = 当日 23:59:59.9999999Z（§6.1）。
        if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dateOnly))
        {
            value = isTo
                ? new DateTime(dateOnly.Year, dateOnly.Month, dateOnly.Day, 23, 59, 59, DateTimeKind.Utc).AddTicks(9999999)
                : new DateTime(dateOnly.Year, dateOnly.Month, dateOnly.Day, 0, 0, 0, DateTimeKind.Utc);
            return true;
        }

        // 统一 UTC 口径（§6.1）：AssumeUniversal 让无偏移时间戳（"2026-12-22T09:00:00"）按 UTC
        // 解释，而非静默落回本机时区；带显式偏移的输入仍按其偏移换算。
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal
                | DateTimeStyles.AllowWhiteSpaces, out var dto))
        {
            value = dto.UtcDateTime;
            return true;
        }

        return false;
    }

    private async Task<int> ExecuteSummaryAsync(
        DateTime from, DateTime to, string? bucket, string? projectId, string? sessionId,
        bool json, IConsole console)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ITokenUsageStore>();
            var summary = await store.SummaryAsync(from, to, bucket, projectId, sessionId);

            var doc = UsageSummaryDocument.From(summary, bucket is not null);
            if (json)
            {
                console.Out.Write(JsonSerializer.Serialize(doc, JsonOutputOptions));
                return 0;
            }

            var table = new Table().Border(TableBorder.Rounded);
            table.AddColumn("Metric");
            table.AddColumn("Value");
            table.AddRow("Range (UTC)", $"{doc.Range.From} ~ {doc.Range.To}");
            table.AddRow("Input tokens", doc.Totals.InputTokens.ToString("N0"));
            table.AddRow("Output tokens", doc.Totals.OutputTokens.ToString("N0"));
            table.AddRow("Cache hit tokens", doc.Totals.CacheHitTokens.ToString("N0"));
            table.AddRow("Cache hit ratio", doc.Totals.CacheHitRatio.ToString("P2"));
            table.AddRow("Turns", doc.Totals.Turns.ToString());
            table.AddRow("Rounds", doc.Totals.Rounds.ToString());
            AnsiConsole.Write(table);

            if (doc.Series is { Count: > 0 })
            {
                var series = new Table().Border(TableBorder.Rounded);
                series.AddColumn("Bucket (UTC)");
                series.AddColumn("Input");
                series.AddColumn("Output");
                series.AddColumn("Cache hit");
                series.AddColumn("Hit %");
                series.AddColumn("Turns");
                series.AddColumn("Rounds");
                foreach (var b in doc.Series)
                {
                    series.AddRow(b.Time,
                        b.InputTokens.ToString("N0"), b.OutputTokens.ToString("N0"),
                        b.CacheHitTokens.ToString("N0"), b.CacheHitRatio.ToString("P1"),
                        b.Turns.ToString(), b.Rounds.ToString());
                }
                AnsiConsole.Write(series);
            }
            return 0;
        }
        catch (Exception ex)
        {
            console.Error.Write(ex.Message + Environment.NewLine);
            return 1;
        }
    }

    private async Task<int> ExecuteTopAsync(
        DateTime from, DateTime to, string by, int limit, bool json, IConsole console)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ITokenUsageStore>();
            var items = await store.TopAsync(by, from, to, limit);

            // join 投影由 store 的 SQL 完成（同库 LEFT JOIN sessions/projects）；命令层只做 JSON 投影。
            // JSON 契约：title/projectName 为裸值或 null（不塞占位符——占位符随语言变，desktop 无法判定），
            // deleted 是显式 flag；key 恒为原始 id，UI 自拼 "xxxx (deleted)" 或本地化文案。
            var enriched = items.Select(item => new UsageTopItem(
                item.Key,
                item.Title,
                item.Model,
                item.ProjectName,
                item.InputTokens, item.OutputTokens, item.CacheHitTokens,
                Math.Round(item.CacheHitRatio, 4), item.Turns, item.Deleted)).ToList();

            var doc = new UsageTopDocument(1, by, enriched);
            if (json)
            {
                console.Out.Write(JsonSerializer.Serialize(doc, JsonOutputOptions));
                return 0;
            }

            var table = new Table().Border(TableBorder.Rounded);
            table.AddColumn("Key");
            if (by == "session")
            {
                table.AddColumn("Title");
                table.AddColumn("Model");
            }
            else if (by == "project")
            {
                table.AddColumn("Name");
            }
            table.AddColumn("Input");
            table.AddColumn("Output");
            table.AddColumn("Cache hit");
            table.AddColumn("Turns");
            foreach (var item in enriched)
            {
                var cells = new List<string> { item.Key };
                // 文本表格：已删除行显示本地化 "xxxx (deleted)"（id 恒可见，不丢归属）。
                if (by == "session")
                {
                    cells.Add(item.Deleted
                        ? CliStrings.Format("UsageDeletedRowFormat", item.Key)
                        : item.Title ?? item.Key);
                    cells.Add(item.Model ?? "");
                }
                else if (by == "project")
                {
                    cells.Add(item.Deleted
                        ? CliStrings.Format("UsageDeletedRowFormat", item.Key)
                        : item.ProjectName ?? "");
                }
                cells.Add(item.InputTokens.ToString("N0"));
                cells.Add(item.OutputTokens.ToString("N0"));
                cells.Add(item.CacheHitTokens.ToString("N0"));
                cells.Add(item.Turns.ToString());
                table.AddRow(cells.Select(Markup.Escape).ToArray());
            }
            AnsiConsole.Write(table);
            return 0;
        }
        catch (Exception ex)
        {
            console.Error.Write(ex.Message + Environment.NewLine);
            return 1;
        }
    }

    /// <summary>
    /// 按 source 的 token 消耗分布（turn | summary | vision）。只呈现每个 source 的
    /// token 总数与百分比（元培拍板 v9：desktop 据此展现饼图，单一序列）。
    /// </summary>
    private async Task<int> ExecuteSourcesAsync(
        DateTime from, DateTime to, string? projectId, string? sessionId,
        bool json, IConsole console)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ITokenUsageStore>();
            var items = await store.SourcesAsync(from, to, projectId, sessionId);
            var doc = UsageSourcesDocument.From(from, to, items);

            if (json)
            {
                console.Out.Write(JsonSerializer.Serialize(doc, JsonOutputOptions));
                return 0;
            }

            var table = new Table().Border(TableBorder.Rounded);
            table.AddColumn("Source");
            table.AddColumn("Tokens");
            table.AddColumn("Share");
            foreach (var item in doc.Items)
            {
                table.AddRow(
                    Markup.Escape(item.Source),
                    item.Tokens.ToString("N0"),
                    item.Share.ToString("P1"));
            }
            AnsiConsole.Write(table);
            return 0;
        }
        catch (Exception ex)
        {
            console.Error.Write(ex.Message + Environment.NewLine);
            return 1;
        }
    }
}

/// <summary>usage summary --json 投影契约（camelCase 字段名由测试锁定）。</summary>
public sealed record UsageSummaryDocument(
    int Version,
    UsageRangeJson Range,
    UsageTotalsJson Totals,
    IReadOnlyList<UsageBucketJson>? Series)
{
    public static UsageSummaryDocument From(TokenUsageSummary s, bool includeSeries) => new(
        1,
        new UsageRangeJson(Format(s.From), Format(s.To)),
        new UsageTotalsJson(s.Totals.InputTokens, s.Totals.OutputTokens,
            s.Totals.CacheHitTokens, Math.Round(s.Totals.CacheHitRatio, 4),
            s.Totals.Turns, s.Totals.Rounds),
        includeSeries && s.Series is not null
            ? s.Series.Select(b => new UsageBucketJson(
                Format(b.From), b.InputTokens, b.OutputTokens,
                b.CacheHitTokens, Math.Round(b.CacheHitRatio, 4), b.Turns, b.Rounds)).ToList()
            : null);

    private static string Format(DateTime utc) =>
        utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
}

public sealed record UsageRangeJson(string From, string To);

public sealed record UsageTotalsJson(
    long InputTokens, long OutputTokens, long CacheHitTokens,
    double CacheHitRatio, int Turns, int Rounds);

/// <summary>
/// 时序桶投影：time 为桶起点（ISO UTC），各指标为该桶内的值——主流图表库（ECharts
/// dataset.source / Chart.js parsing.yAxisKey）可直接绑定 time + 指标列做堆叠柱/叠加折线。
/// 桶终点可由 time + bucket 档位推导，不重复输出。
/// </summary>
public sealed record UsageBucketJson(
    string Time,
    long InputTokens, long OutputTokens, long CacheHitTokens,
    double CacheHitRatio, int Turns, int Rounds);

/// <summary>usage top --json 投影契约（camelCase 字段名由测试锁定）。</summary>
public sealed record UsageTopDocument(
    int Version, string Dimension, IReadOnlyList<UsageTopItem> Items);

public sealed record UsageTopItem(
    string Key,
    string? Title,
    string? Model,
    string? ProjectName,
    long InputTokens,
    long OutputTokens,
    long CacheHitTokens,
    double CacheHitRatio,
    int Turns,
    bool Deleted = false);

/// <summary>usage sources --json 投影契约（camelCase 字段名由测试锁定；v9 饼图直绑形态）。</summary>
public sealed record UsageSourcesDocument(
    int Version,
    UsageRangeJson Range,
    long TotalTokens,
    IReadOnlyList<UsageSourceItemJson> Items)
{
    public static UsageSourcesDocument From(DateTime from, DateTime to, IReadOnlyList<TokenUsageSourceItem> items)
    {
        var total = items.Sum(i => i.Tokens);
        var json = items.Select(i => new UsageSourceItemJson(
            i.Source,
            i.Tokens,
            Share(i.Tokens, total))).ToList();
        return new UsageSourcesDocument(
            1, new UsageRangeJson(Format(from), Format(to)), total, json);
    }

    private static double Share(long part, long whole) => whole > 0 ? Math.Round((double)part / whole, 4) : 0;

    private static string Format(DateTime utc) =>
        utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
}

public sealed record UsageSourceItemJson(
    string Source,
    long Tokens,
    double Share);
