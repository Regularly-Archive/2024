using System.CommandLine;
using System.CommandLine.IO;
using System.CommandLine.Parsing;
using System.Text.Json;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Storage.Usage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// usage summary/top 命令契约测试（usage-statistics-design.md §6.4）。
/// 全部走临时数据库（GUID 命名，结束删除 .db/-wal/-shm），不触碰真实 insighta.db。
/// 锁定：JSON 信封 version、camelCase 字段名、Σseries==totals、top join 投影、非法输入 exit 1。
/// </summary>
public sealed class UsageCommandTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(
        Path.GetTempPath(), $"insighta-usage-cli-{Guid.NewGuid():N}.db");
    private readonly SqliteTokenUsageStore _store;
    private readonly Command _usage;

    public UsageCommandTests()
    {
        _store = new SqliteTokenUsageStore(_dbPath);

        var services = new ServiceCollection();
        services.AddSingleton<ITokenUsageStore>(_store);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        _usage = UsageCommand.Create(scopeFactory);
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var file = _dbPath + suffix;
            if (File.Exists(file))
            {
                try { File.Delete(file); }
                catch (IOException) { /* best-effort */ }
            }
        }
    }

    private async Task<(int Exit, string Stdout, string Stderr)> InvokeAsync(string args)
    {
        var parse = _usage.Parse(args);
        var console = new CapturingConsole();
        var exit = await parse.InvokeAsync(console);
        return (exit, console.Stdout, console.Stderr);
    }

    private async Task SeedAsync(
        string sessionId = "s1", string project = "p1", string model = "workbuddy/auto",
        int input = 100, int output = 20, int cache = 50, int rounds = 3,
        string createdUtc = "2026-12-22T08:30:00.0000000Z")
    {
        await _store.AppendAsync(new TokenUsageRecord
        {
            SessionId = sessionId,
            ProjectId = project,
            Model = model,
            InputTokens = input,
            OutputTokens = output,
            CacheHitTokens = cache,
            Rounds = rounds,
            DurationMs = 1000,
            Status = "completed",
            CreatedAt = DateTimeOffset.Parse(createdUtc, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime
        });
    }

    private void SeedSessionAndProjectTables()
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE sessions (id TEXT PRIMARY KEY, title TEXT, provider TEXT NOT NULL, model TEXT NOT NULL);
            CREATE TABLE projects (id TEXT PRIMARY KEY, name TEXT);
            INSERT INTO sessions VALUES ('s1', '演示会话', 'workbuddy', 'auto');
            INSERT INTO sessions VALUES ('s2', NULL, 'workbuddy', 'auto');
            INSERT INTO projects VALUES ('p1', '日常空间');
            """;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task Sources_Json_Shares_Consistent_And_Table_Renders()
    {
        await SeedAsync(); // turn: in=100 out=20 → tokens=120
        await _store.AppendAsync(new TokenUsageRecord
        {
            SessionId = "s1",
            ProjectId = "p1",
            Model = "workbuddy/auto",
            InputTokens = 60,
            OutputTokens = 40,
            CacheHitTokens = 0,
            Rounds = 1,
            DurationMs = 200,
            Status = "completed",
            Source = TokenUsageRecord.Sources.Summary,
            CreatedAt = DateTimeOffset.Parse("2026-12-22T09:30:00.0000000Z", System.Globalization.CultureInfo.InvariantCulture).UtcDateTime
        }); // summary: tokens=100

        var (exit, stdout, stderr) = await InvokeAsync("sources --from 2026-12-22 --to 2026-12-22 --json");
        Assert.Equal(0, exit);
        Assert.Equal("", stderr);
        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;

        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(220, root.GetProperty("totalTokens").GetInt64());

        var items = root.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());

        var turn = items[0];
        Assert.Equal("turn", turn.GetProperty("source").GetString());
        Assert.Equal(120, turn.GetProperty("tokens").GetInt64());
        Assert.Equal(0.5455, turn.GetProperty("share").GetDouble()); // 写死期望：锁定文档钉死的 4 位舍入口径

        var summary = items[1];
        Assert.Equal("summary", summary.GetProperty("source").GetString());
        Assert.Equal(100, summary.GetProperty("tokens").GetInt64());
        Assert.Equal(0.4545, summary.GetProperty("share").GetDouble());

        // Σshare == 1（饼图自洽；舍入 4 位后偏差可忽略）
        var shareSum = 0.0;
        for (var i = 0; i < items.GetArrayLength(); i++)
        {
            shareSum += items[i].GetProperty("share").GetDouble();
        }
        Assert.Equal(1.0, shareSum, 3);

        // 渲染冒烟：表格经静态 AnsiConsole 输出（CapturingConsole 不可见），只验证命令不失败。
        var (tableExit, _, tableStderr) = await InvokeAsync("sources --from 2026-12-22 --to 2026-12-22");
        Assert.Equal(0, tableExit);
        Assert.Equal("", tableStderr);
    }

    [Fact]
    public async Task Sources_InvalidRange_Exits1()
    {
        var (exit, _, stderr) = await InvokeAsync("sources --from garbage --to 2026-12-22");
        Assert.Equal(1, exit);
        Assert.NotEqual("", stderr);
    }

    [Fact]
    public async Task Sources_EmptyRange_EmptyItems_And_ZeroTotal()
    {
        // 空区间契约（§6.2）：items 为空数组、totalTokens = 0——desktop 饼图空态渲染依据。
        await SeedAsync(); // 库里有数据，但区间完全避开
        var (exit, stdout, stderr) = await InvokeAsync("sources --from 1999-01-01 --to 1999-01-02 --json");
        Assert.Equal(0, exit);
        Assert.Equal("", stderr);
        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal(0, root.GetProperty("totalTokens").GetInt64());
        Assert.Equal(0, root.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Summary_Json_Envelope_CamelCase_And_Values()
    {
        await SeedAsync();
        var (exit, stdout, stderr) = await InvokeAsync("summary --from 2026-12-22 --to 2026-12-22 --json");

        Assert.Equal(0, exit);
        Assert.Equal("", stderr);
        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal("2026-12-22T00:00:00.0000000Z", root.GetProperty("range").GetProperty("from").GetString());
        Assert.Equal("2026-12-22T23:59:59.9999999Z", root.GetProperty("range").GetProperty("to").GetString());
        var totals = root.GetProperty("totals");
        Assert.Equal(100, totals.GetProperty("inputTokens").GetInt64());
        Assert.Equal(20, totals.GetProperty("outputTokens").GetInt64());
        Assert.Equal(50, totals.GetProperty("cacheHitTokens").GetInt64());
        Assert.Equal(0.5, totals.GetProperty("cacheHitRatio").GetDouble(), precision: 4);
        Assert.Equal(1, totals.GetProperty("turns").GetInt32());
        Assert.Equal(3, totals.GetProperty("rounds").GetInt32());
        Assert.False(root.TryGetProperty("series", out _)); // 未传 bucket 时 series 被省略
    }

    [Fact]
    public async Task Summary_WithBucket_SeriesSum_Equals_Totals()
    {
        await SeedAsync();
        await SeedAsync(input: 200, output: 40, cache: 80, rounds: 2, createdUtc: "2026-12-22T09:10:00.0000000Z");
        var (exit, stdout, _) = await InvokeAsync("summary --from 2026-12-22 --to 2026-12-22 --bucket 1h --json");

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        var totals = root.GetProperty("totals");
        var series = root.GetProperty("series");
        Assert.True(series.GetArrayLength() >= 2);
        long sumIn = 0, sumOut = 0;
        foreach (var b in series.EnumerateArray())
        {
            // 桶形态：time 为桶起点（ISO UTC），无 to 字段（可由 time + 档位推导）。
            Assert.False(b.TryGetProperty("to", out _));
            Assert.EndsWith("Z", b.GetProperty("time").GetString()!);
            sumIn += b.GetProperty("inputTokens").GetInt64();
            sumOut += b.GetProperty("outputTokens").GetInt64();
        }
        Assert.Equal(totals.GetProperty("inputTokens").GetInt64(), sumIn);
        Assert.Equal(totals.GetProperty("outputTokens").GetInt64(), sumOut);
        Assert.Equal(300, sumIn);
        // 桶级缓存命中率：找 input=100 的桶（08 桶 cache=50/input=100 → 0.5）；空桶 ratio=0。
        var filled = series.EnumerateArray()
            .First(b => b.GetProperty("inputTokens").GetInt64() == 100);
        Assert.Equal(0.5, filled.GetProperty("cacheHitRatio").GetDouble(), precision: 4);
        Assert.Equal(0, series[0].GetProperty("cacheHitRatio").GetDouble());
    }

    [Fact]
    public async Task Summary_Interprets_ZoneLess_Time_As_Utc_And_Respects_Explicit_Offset()
    {
        await SeedAsync();
        var (exit, stdout, _) = await InvokeAsync(
            "summary --from 2026-12-22T08:30:00 --to 2026-12-22T16:30:00+08:00 --json");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(stdout);
        var range = doc.RootElement.GetProperty("range");
        Assert.Equal(range.GetProperty("from").GetString(), range.GetProperty("to").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("totals").GetProperty("turns").GetInt32());
    }

    [Fact]
    public async Task Top_Session_Ranks_By_Total_Then_Key_And_Marks_Deleted()
    {
        SeedSessionAndProjectTables();
        await SeedAsync("s3", input: 90, output: 20); // s3 不在 sessions 表 = 已删除
        await SeedAsync("s1", input: 100, output: 1);
        await SeedAsync("s2", input: 60, output: 50); // s2 在表内但无标题
        var (exit, stdout, _) = await InvokeAsync(
            "top --by session --limit 2 --from 2026-12-22 --to 2026-12-22 --json");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(stdout);
        var items = doc.RootElement.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        // s2：存在但未命名 → title null + deleted=false；title 不回退 id，key 恒为原始 id。
        Assert.Equal("s2", items[0].GetProperty("key").GetString());
        Assert.False(items[0].TryGetProperty("title", out _));
        Assert.False(items[0].GetProperty("deleted").GetBoolean());
        Assert.Equal("workbuddy/auto", items[0].GetProperty("model").GetString());
        // s3：已删除 → deleted=true + title null；model 仍来自用量行快照（删除不丢）。
        Assert.Equal("s3", items[1].GetProperty("key").GetString());
        Assert.False(items[1].TryGetProperty("title", out _));
        Assert.True(items[1].GetProperty("deleted").GetBoolean());
        Assert.Equal("workbuddy/auto", items[1].GetProperty("model").GetString());
        // item 级缓存命中率（s2: cache=50/input=60 → 0.8333）。
        Assert.Equal(0.8333, items[0].GetProperty("cacheHitRatio").GetDouble(), precision: 4);
    }

    [Fact]
    public async Task Top_Project_Marks_Deleted_And_No_Name_When_Project_Missing()
    {
        SeedSessionAndProjectTables(); // projects 表只有 p1
        await SeedAsync("s9", project: "p9"); // 用量行挂在项目 p9（已删除/从未注册）
        var (exit, stdout, _) = await InvokeAsync(
            "top --by project --from 2026-12-22 --to 2026-12-22 --json");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(stdout);
        var item = doc.RootElement.GetProperty("items")[0];
        Assert.Equal("p9", item.GetProperty("key").GetString());
        Assert.True(item.GetProperty("deleted").GetBoolean());
        Assert.False(item.TryGetProperty("projectName", out _));
    }

    [Fact]
    public async Task Top_Text_Table_With_Deleted_Row_Does_Not_Fail()
    {
        // 渲染冒烟：表格经静态 AnsiConsole 输出（CapturingConsole 不可见），只验证含已删除行时命令不失败。
        SeedSessionAndProjectTables();
        await SeedAsync("s3"); // 已删除
        var (exit, _, stderr) = await InvokeAsync(
            "top --by session --from 2026-12-22 --to 2026-12-22");
        Assert.Equal(0, exit);
        Assert.Equal("", stderr);
    }

    [Fact]
    public async Task Top_Table_Renders_Literal_Brackets()
    {
        await SeedAsync(model: "provider/[model]");
        var (exit, _, stderr) = await InvokeAsync("top --by model --from 2026-12-22 --to 2026-12-22");
        Assert.Equal("", stderr);
        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task Top_Session_Json_Joins_Title_And_Model()
    {
        await SeedAsync();
        SeedSessionAndProjectTables();
        var (exit, stdout, _) = await InvokeAsync("top --by session --from 2026-12-22 --to 2026-12-22 --json");

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal("session", root.GetProperty("dimension").GetString());
        var item = root.GetProperty("items")[0];
        Assert.Equal("s1", item.GetProperty("key").GetString());
        Assert.Equal("演示会话", item.GetProperty("title").GetString());
        Assert.Equal("workbuddy/auto", item.GetProperty("model").GetString());
        Assert.False(item.GetProperty("deleted").GetBoolean());
        Assert.Equal(100, item.GetProperty("inputTokens").GetInt64());
    }

    [Fact]
    public async Task Top_Project_Json_Joins_Name()
    {
        await SeedAsync();
        SeedSessionAndProjectTables();
        var (exit, stdout, _) = await InvokeAsync("top --by project --from 2026-12-22 --to 2026-12-22 --json");

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(stdout);
        var item = doc.RootElement.GetProperty("items")[0];
        Assert.Equal("p1", item.GetProperty("key").GetString());
        Assert.Equal("日常空间", item.GetProperty("projectName").GetString());
        Assert.False(item.GetProperty("deleted").GetBoolean());
    }

    [Fact]
    public async Task Top_Model_Json_Key_Is_Label_No_Join_Fields()
    {
        await SeedAsync();
        var (exit, stdout, _) = await InvokeAsync("top --by model --from 2026-12-22 --to 2026-12-22 --json");

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(stdout);
        var item = doc.RootElement.GetProperty("items")[0];
        Assert.Equal("workbuddy/auto", item.GetProperty("key").GetString());
        Assert.False(item.TryGetProperty("title", out _));
        Assert.False(item.TryGetProperty("model", out _));
        Assert.False(item.TryGetProperty("projectName", out _));
        // deleted 是非可空 bool：model 维度 wire 上恒序列化为 false（不省略），desktop 契约以此锁定。
        Assert.False(item.GetProperty("deleted").GetBoolean());
    }

    [Theory]
    [InlineData("summary --bucket 1m --from 2026-12-22 --to 2026-12-22")] // 1m 歧义拼写必须拒绝
    [InlineData("top")]                                                   // 缺 --by
    [InlineData("top --by user --from 2026-12-22 --to 2026-12-22")]       // 非法维度
    [InlineData("top --by model --limit 0 --from 2026-12-22 --to 2026-12-22")]
    [InlineData("summary --from not-a-date")]                             // 非法时间
    [InlineData("summary --from 2026-12-22 --to 2026-12-21")]             // 区间倒置
    public async Task Invalid_Input_Exits_1_With_Stderr(string args)
    {
        await SeedAsync();
        var (exit, _, stderr) = await InvokeAsync(args);
        Assert.Equal(1, exit);
        Assert.NotEqual("", stderr);
    }

    /// <summary>捕获 ctx.Console 输出的 IConsole（handler 写 ctx.Console，TestConsole 会吞掉）。</summary>
    private sealed class CapturingConsole : IConsole
    {
        private readonly StringWriter _out = new();
        private readonly StringWriter _err = new();

        public CapturingConsole()
        {
            Out = new Adapter(_out);
            Error = new Adapter(_err);
        }

        public IStandardStreamWriter Out { get; }
        public IStandardStreamWriter Error { get; }
        public string Stdout => _out.ToString();
        public string Stderr => _err.ToString();
        public bool IsInputRedirected => false;
        public bool IsOutputRedirected => false;
        public bool IsErrorRedirected => false;
        public void ResetColor() { }

        private sealed class Adapter(TextWriter writer) : IStandardStreamWriter
        {
            public void Write(string? value) => writer.Write(value);
        }
    }
}
