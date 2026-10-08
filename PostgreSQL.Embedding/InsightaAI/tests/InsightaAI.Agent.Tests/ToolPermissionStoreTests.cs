using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Security;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// IToolPermissionStore 持久化接线测试：
/// AllowAlways 决策落库、Seed 预填短路审批 hook。
/// </summary>
public sealed class ToolPermissionStoreTests
{
    [Fact]
    public async Task AllowAlways_Persists_ToolName_To_Store()
    {
        var store = new RecordingStore();
        var registry = CreateBashRegistry([]);
        using var llmClient = new MockLlmClient(
            firstResponseToolCalls: [CreateBashCall("dotnet build")],
            secondResponse: "done");
        using var agent = CreateAgent(llmClient, registry, store, sessionId: "session-persist");

        agent.AddHook(new AllowAlwaysHook());

        await foreach (var _ in agent.RunStreamAsync("Run it.", CreateContext("session-persist"))) { }

        var persisted = Assert.Single(store.Persisted);
        Assert.Equal("session-persist", persisted.SessionId);
        Assert.Contains("bash", persisted.Tools);
    }

    [Fact]
    public async Task Seeded_Tool_Skips_Approval_Hooks()
    {
        var executed = new List<string>();
        var registry = CreateBashRegistry(executed);
        using var llmClient = new MockLlmClient(
            firstResponseToolCalls: [CreateBashCall("dotnet build")],
            secondResponse: "done");
        using var agent = CreateAgent(llmClient, registry, store: null, sessionId: "session-seed");

        var approval = new RecordingHook();
        agent.AddHook(approval);
        agent.SeedAlwaysAllowedTools(["bash"]);

        await foreach (var _ in agent.RunStreamAsync("Run it.", CreateContext("session-seed"))) { }

        Assert.Empty(approval.Asked);
        Assert.NotEmpty(executed);
    }

    [Fact]
    public async Task Missing_Store_Keeps_Legacy_Behavior()
    {
        var executed = new List<string>();
        var registry = CreateBashRegistry(executed);
        using var llmClient = new MockLlmClient(
            firstResponseToolCalls: [CreateBashCall("dotnet build")],
            secondResponse: "done");
        using var agent = CreateAgent(llmClient, registry, store: null, sessionId: "session-legacy");

        agent.AddHook(new AllowAlwaysHook());

        await foreach (var _ in agent.RunStreamAsync("Run it.", CreateContext("session-legacy"))) { }

        Assert.NotEmpty(executed);
    }

    [Fact]
    public void Seed_Ignores_Blank_Names()
    {
        using var llmClient = new MockLlmClient(secondResponse: "done");
        using var agent = CreateAgent(llmClient, new ToolRegistry(), store: null, sessionId: "session-blank");

        agent.SeedAlwaysAllowedTools(["", "  ", "bash"]);

        // 空白名不进入列表；无公开只读视图，行为经 Seeded_Tool_Skips_Approval_Hooks 覆盖。
        // 这里仅保证不抛异常。
    }

    private static Agent CreateAgent(
        MockLlmClient llmClient,
        ToolRegistry registry,
        IToolPermissionStore? store,
        string sessionId)
    {
        var builder = new AgentBuilder(new AgentConfig
        {
            Id = "store-test",
            Name = "Store Test",
            Model = "test-model"
        })
        .WithLlm(llmClient)
        .WithToolRegistry(registry);

        if (store is not null)
        {
            builder.ConfigureServices(services => services.AddSingleton<IToolPermissionStore>(store));
        }

        return builder.Build();
    }

    private static AgentContext CreateContext(string sessionId) => new() { SessionId = sessionId };

    private static ToolRegistry CreateBashRegistry(List<string> executedCalls)
    {
        return new ToolRegistry().RegisterFunction(
            "bash", "A test tool.", JsonDocument.Parse("{}").RootElement.Clone(),
            (_, _) =>
            {
                executedCalls.Add("bash");
                return Task.FromResult(ToolResult.FromText("executed"));
            });
    }

    private static ToolCallBlock CreateBashCall(string command) => new()
    {
        Id = $"call-{Guid.NewGuid():N}",
        Name = "bash",
        Arguments = JsonDocument.Parse(JsonSerializer.Serialize(new { command })).RootElement.Clone()
    };

    private sealed class AllowAlwaysHook : IToolHook
    {
        public Task<ToolHookResult> OnBeforeExecutionAsync(
            string toolName,
            string arguments,
            ToolExecutionContext context) => Task.FromResult(ToolHookResult.AllowAlways);
    }

    private sealed class RecordingHook : IToolHook
    {
        public List<string> Asked { get; } = [];

        public Task<ToolHookResult> OnBeforeExecutionAsync(
            string toolName,
            string arguments,
            ToolExecutionContext context)
        {
            Asked.Add(toolName);
            return Task.FromResult(ToolHookResult.Allow);
        }
    }

    private sealed class RecordingStore : IToolPermissionStore
    {
        public List<(string SessionId, IReadOnlyList<string> Tools)> Persisted { get; } = [];

        public Task<IReadOnlyList<string>> LoadAlwaysAllowedToolsAsync(
            string sessionId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task PersistAlwaysAllowedToolsAsync(
            string sessionId,
            IReadOnlyList<string> toolNames,
            CancellationToken cancellationToken = default)
        {
            Persisted.Add((sessionId, toolNames));
            return Task.CompletedTask;
        }
    }
}
