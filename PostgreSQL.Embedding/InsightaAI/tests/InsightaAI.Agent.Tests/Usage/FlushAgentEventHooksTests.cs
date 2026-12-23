using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Models;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// Agent.FlushAgentEventHooksAsync 契约（usage-statistics-design.md §7.1）：
/// 无 flushable hook 时 no-op；flushable 被 drain；单个 hook 异常不阻断其余 hook 与退出路径。
/// </summary>
public sealed class FlushAgentEventHooksTests
{
    private static Agent CreateAgent() => new(new AgentConfig
    {
        Id = "flush-hooks-test",
        Name = "Test",
        Model = "mock"
    }, new MockLlmClient(response: "done"), new ToolRegistry());

    [Fact]
    public async Task NoFlushableHooks_IsNoOp()
    {
        using var agent = CreateAgent();
        agent.AddAgentHook(new PlainHook());

        // 无 IFlushableAgentHook：drain 必须安全完成（不抛），普通 hook 不受影响。
        await agent.FlushAgentEventHooksAsync();
    }

    [Fact]
    public async Task FlushableHook_Gets_Flushed()
    {
        using var agent = CreateAgent();
        var flushable = new RecordingFlushableHook();
        agent.AddAgentHook(flushable);

        await agent.FlushAgentEventHooksAsync();
        Assert.Equal(1, flushable.FlushCalls);
    }

    [Fact]
    public async Task ThrowingFlushable_Does_Not_Block_Others()
    {
        using var agent = CreateAgent();
        var throwing = new ThrowingFlushableHook();
        var recording = new RecordingFlushableHook();
        agent.AddAgentHook(throwing);
        agent.AddAgentHook(recording);

        // 第一个 hook 的 FlushAsync 抛异常：drain 不得外抛，第二个 hook 仍被 drain。
        await agent.FlushAgentEventHooksAsync();
        Assert.Equal(1, throwing.FlushCalls);
        Assert.Equal(1, recording.FlushCalls);
    }

    private sealed class PlainHook : IAgentEventHook
    {
        public string Id => "plain";
        public Task OnAgentTurnEndedAsync(AgentEventHookContext context,
            IReadOnlyList<Message> messages, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class RecordingFlushableHook : IFlushableAgentHook
    {
        public string Id => "recording-flushable";
        public int FlushCalls { get; private set; }
        public Task OnAgentTurnEndedAsync(AgentEventHookContext context,
            IReadOnlyList<Message> messages, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task FlushAsync()
        {
            FlushCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingFlushableHook : IFlushableAgentHook
    {
        public string Id => "throwing-flushable";
        public int FlushCalls { get; private set; }
        public Task OnAgentTurnEndedAsync(AgentEventHookContext context,
            IReadOnlyList<Message> messages, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task FlushAsync()
        {
            FlushCalls++;
            throw new InvalidOperationException("simulated flush failure");
        }
    }
}
