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

    /// <summary>辅助调用行（summary/vision）：rounds=1、status=completed（FromAuxiliary 形态）。</summary>
    private static TokenUsageRecord AuxRec(
        string source, string session, string model, DateTime createdAt,
        int input, int output, int cache) => new()
        {
            SessionId = session,
            Model = model,
            InputTokens = input,
            OutputTokens = output,
            CacheHitTokens = cache,
            Rounds = 1,
            DurationMs = 200,
            Status = "completed",
            Source = source,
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
        Assert.Equal(6, summary.Totals.Rounds);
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
    public async Task Sources_Groups_Aggregates_And_Sorts_By_Total_Tokens()
    {
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "m1", "p1", t0, 1000, 100, 900, 3));            // turn 1100
        await db.Store.AppendAsync(Rec("s1", "m1", "p1", t0.AddHours(1), 500, 50, 400, 2)); // turn 550
        await db.Store.AppendAsync(AuxRec(TokenUsageRecord.Sources.Summary, "s1", "m2", t0.AddHours(2), 60, 40, 0));  // 100
        await db.Store.AppendAsync(AuxRec(TokenUsageRecord.Sources.Vision, "s1", "m3", t0.AddHours(3), 20, 5, 0));    // 25

        var sources = await db.Store.SourcesAsync(t0.AddMinutes(-1), t0.AddHours(4));

        Assert.Equal(3, sources.Count);
        Assert.Equal("turn", sources[0].Source);
        Assert.Equal(1650, sources[0].Tokens);
        Assert.Equal("summary", sources[1].Source);
        Assert.Equal(100, sources[1].Tokens);
        Assert.Equal("vision", sources[2].Source);
        Assert.Equal(25, sources[2].Tokens);
    }

    [Fact]
    public async Task Sources_Respects_Range_And_Scope_Filters()
    {
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "m", "p1", t0, 100, 10, 0, 1));                  // 区间内 s1
        await db.Store.AppendAsync(Rec("s2", "m", "p1", t0.AddHours(1), 200, 20, 0, 1));      // 区间内 s2
        await db.Store.AppendAsync(AuxRec(TokenUsageRecord.Sources.Summary, "s1", "m", t0.AddHours(9), 50, 5, 0)); // 区间外

        var all = await db.Store.SourcesAsync(t0.AddMinutes(-1), t0.AddHours(2));
        Assert.Single(all);
        Assert.Equal("turn", all[0].Source);
        Assert.Equal(330, all[0].Tokens);

        var bySession = await db.Store.SourcesAsync(t0.AddMinutes(-1), t0.AddHours(2), sessionId: "s1");
        Assert.Single(bySession);
        Assert.Equal(110, bySession[0].Tokens);

        var byProject = await db.Store.SourcesAsync(t0.AddMinutes(-1), t0.AddHours(2), projectId: "p1");
        Assert.Single(byProject);
        Assert.Equal(330, byProject[0].Tokens);
    }

    [Fact]
    public async Task Sources_Ties_Fall_Back_To_Source_Dictionary_Order()
    {
        // 文档承诺（§6.2）：tokens 并列时按 source 字典序稳定排序。
        // 早期版本 ORDER BY 缺 source ASC 时本用例会翻车（仅 tokens 降序测不出）。
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(AuxRec(TokenUsageRecord.Sources.Vision, "s1", "m", t0, 50, 5, 0));             // 55
        await db.Store.AppendAsync(AuxRec(TokenUsageRecord.Sources.Summary, "s1", "m", t0.AddHours(1), 50, 5, 0)); // 55

        var sources = await db.Store.SourcesAsync(t0.AddMinutes(-1), t0.AddHours(2));

        Assert.Equal(2, sources.Count);
        Assert.Equal(55, sources[0].Tokens);
        Assert.Equal("summary", sources[0].Source); // 字典序 summary < vision
        Assert.Equal("vision", sources[1].Source);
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
        Assert.Equal(summary.Totals.Rounds, summary.Series.Sum(b => b.Rounds));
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
        Assert.Equal(4, bucket.Rounds);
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
        Assert.False(bySession[0].Deleted);

        var byProject = await db.Store.TopAsync("project", t0.AddMinutes(-1), t0.AddMinutes(1));
        Assert.Equal("p1", byProject[0].Key);
        Assert.Equal("日常空间", byProject[0].ProjectName);
        Assert.False(byProject[0].Deleted);
    }

    [Fact]
    public async Task Top_Marks_Deleted_When_Join_Misses_But_Table_Exists()
    {
        using var db = new TempUsageDatabase();
        // join 表存在，但用量行挂的 id 不在表内 = 已删除（s2 命中、s3 未命中对照）。
        db.ExecuteSql("""
            CREATE TABLE sessions (id TEXT PRIMARY KEY, title TEXT, provider TEXT NOT NULL, model TEXT NOT NULL);
            CREATE TABLE projects (id TEXT PRIMARY KEY, name TEXT);
            INSERT INTO sessions VALUES ('s2', NULL, 'workbuddy', 'auto');
            INSERT INTO projects VALUES ('p1', '日常空间');
            """);
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s2", "workbuddy/auto", "p1", t0, 100, 10, 20, 2));
        await db.Store.AppendAsync(Rec("s3", "workbuddy/auto", "p9", t0, 50, 5, 0, 1));

        var bySession = await db.Store.TopAsync("session", t0.AddMinutes(-1), t0.AddMinutes(1));
        Assert.False(bySession[0].Deleted); // s2：在表内但未命名 → 不是 deleted
        Assert.Null(bySession[0].Title);
        Assert.Equal("workbuddy/auto", bySession[0].Model);
        Assert.True(bySession[1].Deleted); // s3：join 未命中 → deleted
        Assert.Null(bySession[1].Title);

        var byProject = await db.Store.TopAsync("project", t0.AddMinutes(-1), t0.AddMinutes(1));
        Assert.Equal(2, byProject.Count);
        Assert.False(byProject[0].Deleted); // p1 命中
        Assert.True(byProject[1].Deleted);  // p9 未命中
        Assert.Null(byProject[1].ProjectName);
    }

    [Fact]
    public async Task Top_Session_Model_Comes_From_Row_Snapshot_Not_Sessions_Current_Value()
    {
        using var db = new TempUsageDatabase();
        // sessions 表当前值与用量行快照分歧：top 的 model 必须显示行快照（MIN 保证多模型会话取值确定），
        // 且 /model 切换不追溯改写历史统计的模型标签。
        db.ExecuteSql("""
            CREATE TABLE sessions (id TEXT PRIMARY KEY, title TEXT, provider TEXT NOT NULL, model TEXT NOT NULL);
            INSERT INTO sessions VALUES ('s1', '演示会话', 'workbuddy', 'old-model');
            """);
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "workbuddy/new-model-b", "p1", t0, 100, 10, 20, 2));
        await db.Store.AppendAsync(Rec("s1", "workbuddy/new-model-a", "p1", t0, 50, 5, 0, 1));

        var bySession = await db.Store.TopAsync("session", t0.AddMinutes(-1), t0.AddMinutes(1));
        var top = Assert.Single(bySession);
        Assert.Equal("workbuddy/new-model-a", top.Model); // MIN(行快照) ≠ sessions 当前值 old-model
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
        // model 仍来自行快照 t.model（降级不丢模型口径）；无表可关联不算 deleted。
        Assert.Equal("m", bySession[0].Model);
        Assert.False(bySession[0].Deleted);

        var byProject = await db.Store.TopAsync("project", t0.AddMinutes(-1), t0.AddMinutes(1));
        Assert.Equal("p1", byProject[0].Key);
        Assert.Null(byProject[0].ProjectName);
        Assert.False(byProject[0].Deleted);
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

    // ---------- v1.1 辅助行聚合口径（D9：tokens 全量纳入，turns/rounds 只数 turn 行） ----------

    [Fact]
    public async Task Auxiliary_Rows_Count_Tokens_But_Not_Turns_Or_Rounds()
    {
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "main/model", "p1", t0, 100, 20, 30, 3));
        await db.Store.AppendAsync(AuxRec("summary", "s1", "sec/summary-model", t0.AddMinutes(1), 10, 5, 0));
        await db.Store.AppendAsync(AuxRec("vision", "s1", "vision/model", t0.AddMinutes(2), 500, 30, 0));

        var from = t0.AddMinutes(-1);
        var to = t0.AddMinutes(3);
        var summary = await db.Store.SummaryAsync(from, to);

        // tokens：全部 source 真实花费（100+10+500 / 20+5+30 / 30+0+0）
        Assert.Equal(610, summary.Totals.InputTokens);
        Assert.Equal(55, summary.Totals.OutputTokens);
        Assert.Equal(30, summary.Totals.CacheHitTokens);
        // turns/rounds：只数 turn 行（辅助行 rounds=1 不得混入）
        Assert.Equal(1, summary.Totals.Turns);
        Assert.Equal(3, summary.Totals.Rounds);
    }

    [Fact]
    public async Task Series_Auxiliary_Mixed_Keeps_Sum_Equal_To_Totals()
    {
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "main/model", null, t0, 100, 20, 30, 3));
        await db.Store.AppendAsync(AuxRec("summary", "s1", "sec/summary-model", t0.AddMinutes(90), 10, 5, 0));

        var summary = await db.Store.SummaryAsync(t0, t0.AddHours(2), bucket: "1h");
        Assert.NotNull(summary.Series);
        Assert.Equal(summary.Totals.InputTokens, summary.Series!.Sum(b => b.InputTokens));
        Assert.Equal(summary.Totals.OutputTokens, summary.Series.Sum(b => b.OutputTokens));
        Assert.Equal(summary.Totals.Turns, summary.Series.Sum(b => b.Turns));
        Assert.Equal(summary.Totals.Rounds, summary.Series.Sum(b => b.Rounds));
        // 混合 source 下 turns 仍只数 turn 行（桶间分摊后求和一致）
        Assert.Equal(1, summary.Totals.Turns);
        Assert.Equal(3, summary.Totals.Rounds);
    }

    [Fact]
    public async Task Auxiliary_Only_Bucket_At_Window_End_Is_Not_Cropped()
    {
        using var db = new TempUsageDatabase();
        // to 恰为 1h 桶起点；该桶内只有一行 summary（turns=0 但 tokens>0）——
        // 空桶裁剪判据是 tokens 全零而非 turns==0，否则纯辅助桶被误裁破坏 Σseries==totals。
        var to = new DateTime(2026, 12, 22, 1, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(AuxRec("summary", "s1", "sec/summary-model", to, 10, 5, 0));

        var summary = await db.Store.SummaryAsync(to.AddMinutes(-30), to, bucket: "1h");
        Assert.NotNull(summary.Series);
        // 回归核心：to 所在零宽桶（From == to）保留辅助行花费，未被 turns==0 误裁
        var auxBucket = Assert.Single(summary.Series!, b => b.From == to);
        Assert.Equal(10, auxBucket.InputTokens);
        Assert.Equal(0, auxBucket.Turns); // 辅助行不算 turn
        Assert.Equal(summary.Totals.InputTokens, summary.Series!.Sum(b => b.InputTokens));
    }

    [Fact]
    public async Task Top_By_Session_Model_Snapshot_Turn_Rows_Only()
    {
        using var db = new TempUsageDatabase();
        var t0 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        // 辅助行 model 字典序更小（"a/..." < "b/..."）：MIN 若混入辅助行会取错主模型快照
        await db.Store.AppendAsync(Rec("s1", "b/main-model", null, t0, 100, 20, 30, 3));
        await db.Store.AppendAsync(AuxRec("summary", "s1", "a/secondary-model", t0.AddMinutes(1), 10, 5, 0));

        // 临时库无 sessions 表（降级路径 join_model 同样走 CASE），断言对两路径均成立
        var bySession = await db.Store.TopAsync("session", t0.AddMinutes(-1), t0.AddMinutes(2));
        Assert.Single(bySession);
        Assert.Equal("b/main-model", bySession[0].Model);
        // tokens 含辅助行；turns 只数 turn 行
        Assert.Equal(110, bySession[0].InputTokens);
        Assert.Equal(1, bySession[0].Turns);
    }

    [Fact]
    public async Task TopAsync_SessionDimension_WithSessionsTable_JoinsTitleAndTurnModel()
    {
        // 正常 join 路径（pi review M3-4）：有 sessions 表时 title 来自关联表、
        // join_model 只看 turn 行——辅助行的模型标签不得代表主模型快照
        using var db = new TempUsageDatabase();
        db.ExecuteSql("CREATE TABLE sessions (id TEXT PRIMARY KEY, title TEXT)");
        db.ExecuteSql("INSERT INTO sessions (id, title) VALUES ('s1', 'My Session')");
        var t0 = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
        await db.Store.AppendAsync(Rec("s1", "b/main-model", "proj-1", t0, 100, 20, 30, 3));
        await db.Store.AppendAsync(AuxRec("summary", "s1", "a/secondary-model", t0.AddMinutes(1), 10, 5, 0));
        await db.Store.AppendAsync(AuxRec("vision", "s1", "z/glm-4.5v", t0.AddMinutes(1), 50, 3, 0));

        var bySession = await db.Store.TopAsync("session", t0.AddMinutes(-1), t0.AddMinutes(2));

        var row = Assert.Single(bySession);
        Assert.Equal("s1", row.Key);
        Assert.Equal("My Session", row.Title); // join_title 命中
        Assert.Equal("b/main-model", row.Model); // MIN(CASE source=turn)：summary/vision 的模型不得代表
        Assert.False(row.Deleted); // join 命中（非已删除会话）
        Assert.Equal(160, row.InputTokens); // tokens 三源合计
        Assert.Equal(1, row.Turns);
    }
}
