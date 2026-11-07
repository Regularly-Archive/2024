using System.Text.Json;
using InsightaAI.Agent;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Context;
using InsightaAI.Agent.Models;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using Xunit;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// AgentContextUsageChangedEvent 时序测试：每轮 LLM 请求前推估算事件（50 token 对称去抖），
/// 每次 LLM 响应完成后推真实校准事件（usage.input + output）。
/// 口径为预算分母（MaxContextTokens − ReservedForOutput），与 compaction 阈值同源。
/// </summary>
public sealed class AgentContextUsageChangedEventTests
{
    private const int MaxContextTokens = 2000;
    private const int ReservedForOutput = 500;

    [Fact]
    public async Task SingleRound_EmitsEstimatedBeforeRoundStart_AndRealAfterResponse()
    {
        var client = new MockLlmClient(response: "Hello!");
        using var agent = new Agent(CreateConfig(), client, new ToolRegistry(), contextManager: CreateContextManager());

        var events = await CollectEventsAsync(agent);

        var usageEvents = events.OfType<AgentContextUsageChangedEvent>().ToList();
        Assert.Equal(2, usageEvents.Count);

        var estimated = usageEvents[0];
        Assert.True(estimated.IsEstimated);
        Assert.True(estimated.ContextTokens > 0);
        Assert.Equal(MaxContextTokens, estimated.MaxContextTokens);
        Assert.Equal(MaxContextTokens - ReservedForOutput, estimated.AvailableInputTokens);
        Assert.Equal(
            Math.Round((double)estimated.ContextTokens / estimated.AvailableInputTokens * 100, 2),
            estimated.UsageRatio);

        var real = usageEvents[1];
        Assert.False(real.IsEstimated);
        Assert.Equal(30, real.ContextTokens); // Mock 固定 usage：input 10 + output 20
        Assert.Equal(MaxContextTokens, real.MaxContextTokens);
        Assert.Equal(2.0, real.UsageRatio);

        // 时序：TurnStart → 估算 → RoundStart → 真实 → RoundEnd
        Assert.True(events.IndexOf(estimated) > events.FindIndex(e => e is AgentTurnStartEvent));
        Assert.True(events.IndexOf(estimated) < events.FindIndex(e => e is AgentRoundStartEvent));
        Assert.True(events.IndexOf(real) > events.FindIndex(e => e is AgentRoundStartEvent));
        Assert.True(events.IndexOf(real) < events.FindIndex(e => e is AgentRoundEndEvent));
    }

    [Fact]
    public async Task MultiRound_EstimateGrowsAfterToolResult_AndRealAfterEachResponse()
    {
        var toolCall = new ToolCallBlock
        {
            Id = "call-1",
            Name = "long_output",
            Arguments = JsonSerializer.Deserialize<JsonElement>("{}")
        };
        var client = new MockLlmClient(firstResponseToolCalls: [toolCall], secondResponse: "Done.");

        var toolRegistry = new ToolRegistry();
        toolRegistry.Register(new LongOutputTool());

        using var agent = new Agent(CreateConfig(), client, toolRegistry, contextManager: CreateContextManager());

        var events = await CollectEventsAsync(agent);

        var estimatedEvents = events.OfType<AgentContextUsageChangedEvent>().Where(e => e.IsEstimated).ToList();
        var realEvents = events.OfType<AgentContextUsageChangedEvent>().Where(e => !e.IsEstimated).ToList();

        // 每轮循环顶部 1 个估算，每次响应后 1 个真实
        Assert.Equal(2, estimatedEvents.Count);
        Assert.Equal(2, realEvents.Count);

        // 工具结果（500 字符）追加后，第二轮估算显著增长且越过 50 token 去抖线
        Assert.True(estimatedEvents[1].ContextTokens > estimatedEvents[0].ContextTokens + 50);

        // 真实事件均为 usage 口径（input 10 + output 20）
        Assert.All(realEvents, e => Assert.Equal(30, e.ContextTokens));

        // 最后一个真实事件落在最后一个 RoundStart 之后（响应后校准）
        var lastRoundStart = events.FindLastIndex(e => e is AgentRoundStartEvent);
        Assert.True(events.IndexOf(realEvents[1]) > lastRoundStart);
    }

    [Fact]
    public async Task OmitsRealEvent_WhenUsageNotReported()
    {
        using var agent = new Agent(CreateConfig(), new NoUsageLlmClient(), new ToolRegistry(),
            contextManager: CreateContextManager());

        var events = await CollectEventsAsync(agent);

        var usageEvents = events.OfType<AgentContextUsageChangedEvent>().ToList();
        // usage 未上报：只发估算事件，不发真实校准
        Assert.Single(usageEvents);
        Assert.True(usageEvents[0].IsEstimated);
    }

    [Fact]
    public void WireSerialization_UsesCamelCaseDiscriminator_AndRoundTrips()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var agentEvent = new AgentContextUsageChangedEvent
        {
            AgentId = "wire-agent",
            ContextTokens = 52000,
            IsEstimated = false,
            AvailableInputTokens = 111416,
            MaxContextTokens = 127800
        };

        var json = JsonSerializer.Serialize<AgentEvent>(agentEvent, options);

        Assert.Contains("\"$type\":\"agentContextUsageChanged\"", json);
        Assert.Contains("\"contextTokens\":52000", json);
        Assert.Contains("\"isEstimated\":false", json);
        Assert.Contains("\"availableInputTokens\":111416", json);
        Assert.Contains("\"maxContextTokens\":127800", json);
        Assert.Contains("\"usageRatio\":", json);

        var deserialized = Assert.IsType<AgentContextUsageChangedEvent>(JsonSerializer.Deserialize<AgentEvent>(json, options));
        Assert.Equal(agentEvent.ContextTokens, deserialized.ContextTokens);
        Assert.Equal(agentEvent.IsEstimated, deserialized.IsEstimated);
        Assert.Equal(agentEvent.AvailableInputTokens, deserialized.AvailableInputTokens);
        Assert.Equal(agentEvent.MaxContextTokens, deserialized.MaxContextTokens);
        Assert.Equal(agentEvent.Type, deserialized.Type);
    }

    private static async Task<List<AgentEvent>> CollectEventsAsync(Agent agent)
    {
        var events = new List<AgentEvent>();
        await foreach (var @event in agent.RunStreamAsync("What is the status?"))
            events.Add(@event);
        return events;
    }

    private static AgentConfig CreateConfig() => new()
    {
        Id = "context-usage-agent",
        Name = "Context Usage Agent",
        Model = "test-model",
        MaxToolRounds = 3,
        // 足够长的 system prompt，确保首轮估算越过 50 token 去抖线
        CustomInstructions = string.Concat(
            Enumerable.Repeat(
                "You are a meticulous assistant that always explains its reasoning clearly. ", 5))
    };

    private static ContextManager CreateContextManager() => new(
        new CharTokenEstimator(),
        new ContextBudget { MaxContextTokens = MaxContextTokens, ReservedForOutput = ReservedForOutput });

    /// <summary>返回 500 字符文本的工具，制造越过去抖线的轮间估算增长。</summary>
    private sealed class LongOutputTool : ITool
    {
        private static readonly string Payload =
            string.Concat(Enumerable.Repeat("analysis result line ", 25));

        public string Name => "long_output";

        public ToolDefinition Definition => new()
        {
            Name = Name,
            Description = "Returns a long output for context usage estimation tests.",
            Schema = JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\",\"properties\":{}}")
        };

        public Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context) =>
            Task.FromResult(ToolResult.FromText(Payload));
    }

    /// <summary>单轮纯文本响应且不携带 usage 的脚本化客户端。</summary>
    private sealed class NoUsageLlmClient : ILlmClient
    {
        private sealed class NoUsageLlmStream : LlmStream
        {
            public bool IsCompleted { get; private set; }
            public bool IsAborted { get; private set; }

            public async IAsyncEnumerator<StreamEvent> GetAsyncEnumerator(
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                yield return new DoneEvent { Reason = DoneReason.Complete };
                IsCompleted = true;
            }

            public Task<LlmResponse> GetResponseAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(new LlmResponse
                {
                    Model = "test-model",
                    Content = [new TextBlock { Text = "Answer without usage." }],
                    FinishReason = DoneReason.Complete,
                    Usage = null
                });

            public void Abort() => IsAborted = true;

            public void Dispose()
            {
            }
        }

        public LlmStream Streaming(LlmRequest request) => new NoUsageLlmStream();

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public string AdapterName => "no-usage-test";

        public bool SupportsReasoning => false;

        public void Dispose()
        {
        }
    }
}
