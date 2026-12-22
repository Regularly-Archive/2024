using InsightaAI.Agent.Storage.Usage;

namespace InsightaAI.Agent.Tests.Usage;

public class SqliteTokenUsageStoreTests
{
    private static TokenUsageRecord Rec(
        string session, string model, string? project, DateTime createdAt,
        int input, int output, int cache, int rounds) => new()
        {
            SessionId = session,
            ProjectId = project,
            Model = model,
            InputTokens = input,
            OutputTokens = output,
            CacheHitTokens = cache,
            Rounds = rounds,
            DurationMs = 1000,
            Status = "completed",
            CreatedAt = createdAt
        };

    [Fact]
    public async Task Append_Then_Summary_Totals_And_Top_Grouping_Work()
    {
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "openai/gpt-x", "p1", t0, 100, 20, 30, 3));
        await db.Store.AppendAsync(Rec("s2", "openai/gpt-x", "p1", t0.AddHours(1), 200, 40, 60, 2));
        await db.Store.AppendAsync(Rec("s2", "anthropic/claude-y", null, t0.AddHours(2), 50, 10, 5, 1));

        var from = t0.AddMinutes(-1);
        var to = t0.AddHours(3);
        var summary = await db.Store.SummaryAsync(from, to);
        Assert.Equal(350, summary.Totals.InputTokens);
        Assert.Equal(70, summary.Totals.OutputTokens);
        Assert.Equal(95, summary.Totals.CacheHitTokens);
        Assert.Equal(3, summary.Totals.Turns);
        Assert.Equal(6, summary.Totals.LlmCalls);
        Assert.Null(summary.Series);

        var byModel = await db.Store.TopAsync("model", from, to);
        Assert.Equal("openai/gpt-x", byModel[0].Key);
        Assert.Equal(300, byModel[0].InputTokens);
        Assert.Equal("anthropic/claude-y", byModel[1].Key);

        var bySession = await db.Store.TopAsync("session", from, to);
        Assert.Equal("s2", bySession[0].Key); // 250+50 > 100

        var byProject = await db.Store.TopAsync("project", from, to);
        Assert.Equal("p1", byProject[0].Key);
        Assert.Equal("", byProject[1].Key); // NULL project 归「无项目」组
    }

    [Fact]
    public async Task Summary_With_Bucket_Keeps_Series_Sum_Equal_To_Totals_And_Fills_Empty_Buckets()
    {
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "m", null, t0, 100, 10, 20, 2));
        await db.Store.AppendAsync(Rec("s1", "m", null, t0.AddHours(2), 200, 20, 40, 3));

        var summary = await db.Store.SummaryAsync(t0, t0.AddHours(3), bucket: "1h");
        Assert.NotNull(summary.Series);
        Assert.True(summary.Series!.Count >= 3); // 空桶填零，连续时间轴
        Assert.Equal(summary.Totals.InputTokens, summary.Series.Sum(b => b.InputTokens));
        Assert.Equal(summary.Totals.OutputTokens, summary.Series.Sum(b => b.OutputTokens));
        Assert.Equal(summary.Totals.CacheHitTokens, summary.Series.Sum(b => b.CacheHitTokens));
        Assert.Equal(summary.Totals.Turns, summary.Series.Sum(b => b.Turns));
        Assert.Equal(summary.Totals.LlmCalls, summary.Series.Sum(b => b.LlmCalls));
        Assert.Contains(summary.Series, b => b.InputTokens == 0); // 空桶存在
    }

    [Fact]
    public async Task Narrow_Window_With_Large_Bucket_Clips_To_Window_And_Excludes_Outside_Rows()
    {
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        // 同一小时内：00:05 在窗口外，00:30 在窗口内
        await db.Store.AppendAsync(Rec("s1", "m", null, t0.AddMinutes(5), 999, 0, 0, 1));
        await db.Store.AppendAsync(Rec("s1", "m", null, t0.AddMinutes(30), 300, 30, 60, 4));

        var from = t0.AddMinutes(10);
        var to = t0.AddMinutes(50);
        var summary = await db.Store.SummaryAsync(from, to, bucket: "1h");

        Assert.Equal(300, summary.Totals.InputTokens); // 窗口外 999 被过滤
        Assert.NotNull(summary.Series);
        Assert.Single(summary.Series!);
        var bucket = summary.Series![0];
        Assert.Equal(from, bucket.From); // 裁剪到窗口
        Assert.Equal(to, bucket.To);
        Assert.Equal(300, bucket.InputTokens);
        Assert.Equal(4, bucket.LlmCalls);
        Assert.Equal(summary.Totals.InputTokens, summary.Series.Sum(b => b.InputTokens));
    }

    [Theory]
    [InlineData("15min")]
    [InlineData("1h")]
    [InlineData("1d")]
    [InlineData("1w")]
    [InlineData("1mo")]
    public async Task All_Five_Buckets_Produce_Valid_Series(string bucket)
    {
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "m", "p1", t0, 100, 10, 20, 2));

        var summary = await db.Store.SummaryAsync(t0.AddMinutes(-1), t0.AddDays(1), bucket: bucket);
        Assert.NotNull(summary.Series);
        Assert.NotEmpty(summary.Series!);
        Assert.All(summary.Series!, b =>
        {
            Assert.True(b.From <= b.To);
            Assert.True(b.From >= t0.AddMinutes(-1));
            Assert.True(b.To <= t0.AddDays(1));
        });
        Assert.Equal(summary.Totals.InputTokens, summary.Series!.Sum(b => b.InputTokens));
    }

    [Fact]
    public async Task Top_With_Sessions_And_Projects_Tables_Joins_Title_Model_Name()
    {
        using var db = new TempUsageDatabase();
        // 临时库建 join 表（最小列集，与生产 sessions/projects 表 join 列一致）。
        db.ExecuteSql("""
            CREATE TABLE sessions (id TEXT PRIMARY KEY, title TEXT, provider TEXT NOT NULL, model TEXT NOT NULL);
            CREATE TABLE projects (id TEXT PRIMARY KEY, name TEXT);
            INSERT INTO sessions VALUES ('s1', '演示会话', 'workbuddy', 'auto');
            INSERT INTO projects VALUES ('p1', '日常空间');
            """);
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "workbuddy/auto", "p1", t0, 100, 10, 20, 2));

        var bySession = await db.Store.TopAsync("session", t0.AddMinutes(-1), t0.AddMinutes(1));
        Assert.Equal("s1", bySession[0].Key);
        Assert.Equal("演示会话", bySession[0].Title);
        Assert.Equal("workbuddy/auto", bySession[0].Model);

        var byProject = await db.Store.TopAsync("project", t0.AddMinutes(-1), t0.AddMinutes(1));
        Assert.Equal("p1", byProject[0].Key);
        Assert.Equal("日常空间", byProject[0].ProjectName);
    }

    [Fact]
    public async Task Top_Without_Sessions_Projects_Tables_Degrades_Without_Join()
    {
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "m", "p1", t0, 100, 10, 20, 2));

        // 临时库只有 token_usages（无 sessions/projects）：join 表缺失应降级而非抛 no such table。
        var bySession = await db.Store.TopAsync("session", t0.AddMinutes(-1), t0.AddMinutes(1));
        Assert.Equal("s1", bySession[0].Key);
        Assert.Equal(100, bySession[0].InputTokens);
        Assert.Null(bySession[0].Title);
        Assert.Null(bySession[0].Model);

        var byProject = await db.Store.TopAsync("project", t0.AddMinutes(-1), t0.AddMinutes(1));
        Assert.Equal("p1", byProject[0].Key);
        Assert.Null(byProject[0].ProjectName);
    }

    [Fact]
    public async Task Buckets_Are_Utc_Aligned_Regardless_Of_Machine_Timezone()
    {
        using var db = new TempUsageDatabase();
        var utcHour = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "m", null, utcHour.AddMinutes(30), 100, 10, 20, 2));

        var summary = await db.Store.SummaryAsync(utcHour, utcHour.AddHours(1), bucket: "1h");
        Assert.NotNull(summary.Series);
        Assert.Single(summary.Series!);
        Assert.Equal(utcHour, summary.Series![0].From);
        Assert.Equal(utcHour.AddHours(1), summary.Series[0].To);
        Assert.Equal(100, summary.Series[0].InputTokens);
    }

    [Fact]
    public async Task Invalid_Bucket_And_Dimension_Throw()
    {
        using var db = new TempUsageDatabase();
        var t0 = DateTime.UtcNow.AddHours(-1);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            db.Store.SummaryAsync(t0, DateTime.UtcNow, bucket: "1m"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            db.Store.TopAsync("provider", t0, DateTime.UtcNow));
    }
}
