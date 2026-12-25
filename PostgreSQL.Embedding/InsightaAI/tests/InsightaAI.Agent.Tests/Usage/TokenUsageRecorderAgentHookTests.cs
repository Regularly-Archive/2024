using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage.Usage;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Tests.Usage;

public class TokenUsageRecorderAgentHookTests
{
    private static AgentTurnEndEvent TurnEnd(AgentStatus status, TokenUsage? usage) => new()
    {
        AgentId = "test-agent",
        Result = new AgentResult
        {
            Status = status,
            Usage = usage,
            Rounds = 3,
            DurationMs = 1234
        }
    };

    [Theory]
    [InlineData(AgentStatus.Completed, "completed")]
    [InlineData(AgentStatus.Failed, "failed")]
    public async Task OnTurnEnded_Writes_One_Row_With_Status_And_Usage(AgentStatus status, string expectedStatus)
    {
        using var db = new TempUsageDatabase();
        var hook = new TokenUsageRecorderAgentHook(
            db.Store, "s1", "p1", "opencode/deepseek-v4-flash");
        var context = AgentEventHookContext.Create("s1", TurnEnd(
            status, new TokenUsage
            {
                InputTokens = 500,
                OutputTokens = 100,
                CacheHitTokens = 200
            }));

        await hook.OnAgentTurnEndedAsync(context, []);
        await hook.FlushAsync();

        var summary = await db.Store.SummaryAsync(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(1, summary.Totals.Turns);
        Assert.Equal(500, summary.Totals.InputTokens);
        Assert.Equal(100, summary.Totals.OutputTokens);
        Assert.Equal(200, summary.Totals.CacheHitTokens);
        Assert.Equal(3, summary.Totals.Rounds);
        var topModel = await db.Store.TopAsync("model", DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal("opencode/deepseek-v4-flash", topModel[0].Key);

        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = db.Path }.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT status FROM token_usages LIMIT 1";
        Assert.Equal(expectedStatus, (string?)cmd.ExecuteScalar());
    }

    [Fact]
    public async Task OnTurnEnded_With_Null_Usage_Still_Writes_Zero_Usage_Row()
    {
        using var db = new TempUsageDatabase();
        var hook = new TokenUsageRecorderAgentHook(db.Store, "s1", null, "m");
        var context = AgentEventHookContext.Create("s1", TurnEnd(AgentStatus.Failed, null));

        await hook.OnAgentTurnEndedAsync(context, []);
        await hook.FlushAsync();

        var summary = await db.Store.SummaryAsync(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(1, summary.Totals.Turns);
        Assert.Equal(0, summary.Totals.InputTokens);
    }

    [Fact]
    public async Task FlushAsync_Is_Idempotent_And_Collects_FireAndForget_Writes()
    {
        using var db = new TempUsageDatabase();
        var hook = new TokenUsageRecorderAgentHook(db.Store, "s1", null, "m");
        var context = AgentEventHookContext.Create("s1", TurnEnd(
            AgentStatus.Completed, new TokenUsage { InputTokens = 42 }));

        // 模拟 Agent 层 fire-and-forget：不 await hook 方法本身
        _ = hook.OnAgentTurnEndedAsync(context, []);
        await hook.FlushAsync();
        await hook.FlushAsync(); // 幂等

        var summary = await db.Store.SummaryAsync(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(42, summary.Totals.InputTokens);
    }

    [Fact]
    public async Task Write_Failure_Does_Not_Throw_And_Flush_Stays_Safe()
    {
        var throwingStore = new ThrowingTokenUsageStore();
        var hook = new TokenUsageRecorderAgentHook(throwingStore, "s1", null, "m");
        var context = AgentEventHookContext.Create("s1", TurnEnd(
            AgentStatus.Completed, new TokenUsage { InputTokens = 42 }));

        await hook.OnAgentTurnEndedAsync(context, []); // 不抛
        await hook.FlushAsync(); // 不抛
        Assert.Equal(1, throwingStore.AppendCalls);
    }

    private sealed class ThrowingTokenUsageStore : ITokenUsageStore
    {
        public int AppendCalls { get; private set; }

        public Task AppendAsync(TokenUsageRecord record, CancellationToken cancellationToken = default)
        {
            AppendCalls++;
            throw new InvalidOperationException("simulated store failure");
        }

        public Task<TokenUsageSummary> SummaryAsync(
            DateTime from, DateTime to, string? bucket = null, string? projectId = null,
            string? sessionId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TokenUsageTopItem>> TopAsync(
            string dimension, DateTime from, DateTime to, int limit = 10,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TokenUsageSourceItem>> SourcesAsync(
            DateTime from, DateTime to, string? projectId = null,
            string? sessionId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
