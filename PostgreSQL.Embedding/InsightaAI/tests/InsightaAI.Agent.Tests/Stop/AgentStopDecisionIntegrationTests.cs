using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Todos;
using InsightaAI.Agent.Stop;
using InsightaAI.Agent.Tools.BuiltIn;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// AgentLoop 级 Stop 判定集成测试（pi review 盲区补强）：
/// 模型停 → 管线拒绝 → 注入入历史 → 消耗一轮 → 收束原因传播到 AgentResult。
/// 孤立的管线单测测不到注入真正进入 LLM 请求与收束原因落进事件的完整链路。
/// </summary>
public sealed class AgentStopDecisionIntegrationTests
{
    /// <summary>内存 todo 存储：write_todo 工具与 TodoStopPolicy 共享同一状态源。</summary>
    private sealed class MemoryTodoStore : ITodoStore
    {
        private readonly Dictionary<string, TodoListState> _states = [];

        public Task<TodoListState?> LoadAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_states.TryGetValue(sessionId, out var state) ? state : null);

        public Task SaveAsync(string sessionId, TodoListState state, CancellationToken cancellationToken = default)
        {
            _states[sessionId] = state;
            return Task.CompletedTask;
        }
    }

    private static ToolCallBlock WriteTodoCall(string callId) => new()
    {
        Id = callId,
        Name = TodoTool.ToolName,
        Arguments = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(new
            {
                todos = new[]
                {
                    new { content = "step one", status = "pending" },
                    new { content = "step two", status = "completed" }
                }
            }))
    };

    private static (Agent Agent, MockLlmClient Mock) CreateAgent(
        MemoryTodoStore store, ToolRegistry toolRegistry, MockLlmClient mock)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILlmClient>(mock);
        services.AddSingleton(toolRegistry);
        services.AddSingleton<ITodoStore>(store);
        services.AddSingleton(new StopDecisionOptions
        {
            Mode = StopCheckMode.Soft,
            Policies = [new TodoStopPolicy(store)]
        });
        var serviceProvider = services.BuildServiceProvider();

        var config = new AgentConfig
        {
            Id = "stop-agent",
            Name = "Stop Agent",
            Model = "test-model",
            MaxToolRounds = 5,
            EnableStopCheck = true
        };
        return (new Agent(config, serviceProvider), mock);
    }

    private static async Task<List<AgentEvent>> RunAsync(Agent agent, string input)
    {
        var events = new List<AgentEvent>();
        await foreach (var evt in agent.RunStreamAsync(input, new AgentContext { SessionId = "stop-itest" }))
        {
            events.Add(evt);
        }

        return events;
    }

    [Fact]
    public async Task StopWithPendingTodos_Nudge_InjectionLandsAndReasonPropagates()
    {
        // 剧本：轮 1 write_todo（1 pending / 1 completed）→ 轮 2 文本停（被拒，注入）
        // → 轮 3 文本停（Soft 已轻推，放行 StoppedAfterNudge）。
        var store = new MemoryTodoStore();
        var toolRegistry = new ToolRegistry();
        toolRegistry.Register(new TodoTool());
        var (agent, mock) = CreateAgent(
            store, toolRegistry,
            new MockLlmClient(
                firstResponseToolCalls: [WriteTodoCall("call-1")],
                secondResponse: "Stopping here."));

        var events = await RunAsync(agent, "do the steps");

        // 断言 1：收束原因与未完成摘要传播到 AgentResult（此前只有孤立单测，无此回归锁）
        var turnEnd = Assert.Single(events.OfType<AgentTurnEndEvent>());
        Assert.Equal(AgentStatus.Completed, turnEnd.Result.Status);
        Assert.Equal(TurnEndReason.StoppedAfterNudge, turnEnd.Result.Reason);
        Assert.Equal("todo: 1 pending, 0 in_progress", turnEnd.Result.UnfinishedSummary);

        // 断言 2：注入消息真正进入第 3 轮 LLM 请求（Source=SystemInjection + reminder 标签）
        Assert.True(mock.Requests.Count >= 3, $"expected >= 3 LLM rounds, got {mock.Requests.Count}");
        var thirdRoundMessages = mock.Requests[2].Messages;
        var injection = Assert.Single(thirdRoundMessages, m =>
            m.Role == MessageRole.User && m.Source == MessageSource.SystemInjection);
        var injectedText = Assert.IsType<TextBlock>(injection.Content.Single()).Text;
        Assert.StartsWith(StopDecisionPipeline.ReminderOpenTag, injectedText);
        Assert.EndsWith(StopDecisionPipeline.ReminderCloseTag, injectedText);
        Assert.Contains("step one", injectedText);

        // 断言 3：用户历史与注入严格区分——注入不伪装普通用户消息
        Assert.DoesNotContain(thirdRoundMessages, m =>
            m.Role == MessageRole.User && m.Source is null && m.Content.Any(c => c is TextBlock { Text: not null } t && t.Text.Contains("unfinished item(s)")));
    }

    [Fact]
    public async Task StopWithClearedTodos_AllowsNaturally_NoInjection()
    {
        // 剧本：轮 1 write_todo（全 completed）→ 轮 2 文本停 → 管线放行，零注入。
        var store = new MemoryTodoStore();
        var toolRegistry = new ToolRegistry();
        toolRegistry.Register(new TodoTool());
        var allDone = WriteTodoCall("call-1") with
        {
            Arguments = JsonSerializer.Deserialize<JsonElement>(
                JsonSerializer.Serialize(new
                {
                    todos = new[] { new { content = "step one", status = "completed" } }
                }))
        };
        var (agent, mock) = CreateAgent(
            store, toolRegistry,
            new MockLlmClient(
                firstResponseToolCalls: [allDone],
                secondResponse: "All done."));

        var events = await RunAsync(agent, "finish the steps");

        var turnEnd = Assert.Single(events.OfType<AgentTurnEndEvent>());
        Assert.Equal(AgentStatus.Completed, turnEnd.Result.Status);
        Assert.Equal(TurnEndReason.Natural, turnEnd.Result.Reason);
        Assert.Null(turnEnd.Result.UnfinishedSummary);

        // 零注入：所有轮次的请求都不含 SystemInjection 消息
        Assert.DoesNotContain(mock.Requests, r =>
            r.Messages.Any(m => m.Source == MessageSource.SystemInjection));
    }
}
