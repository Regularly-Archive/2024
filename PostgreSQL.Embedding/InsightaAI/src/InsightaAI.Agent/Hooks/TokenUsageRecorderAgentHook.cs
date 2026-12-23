using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage.Usage;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Hooks;

/// <summary>
/// Turn 结束时的 token 用量采集钩子（usage-statistics-design.md §5.2）。
/// Agent 框架内部组件：注册于 AgentFactory，消费 AgentTurnEndEvent.Result.Usage 写 insighta.db token_usages。
/// Agent 层以 fire-and-forget 触发 turn-end hook（Agent.cs:446-460），因此本钩子内部 await 落库，
/// 并暴露 <see cref="FlushAsync"/> 供宿主在进程退出路径 drain，消除单发 run 丢末轮行的竞态。
/// </summary>
public sealed class TokenUsageRecorderAgentHook : IFlushableAgentHook
{
    public string Id => "token-usage-recorder";

    private readonly ITokenUsageStore _store;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private readonly List<Task> _pending = [];

    // 宿主注入的身份快照（单 Agent 生命周期内 SessionId / ProjectId / 模型标签稳定）。
    private readonly string _sessionId;
    private readonly string? _projectId;
    private readonly string _model;

    public TokenUsageRecorderAgentHook(
        ITokenUsageStore store,
        string sessionId,
        string? projectId,
        string model,
        ILogger? logger = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _sessionId = sessionId;
        _projectId = string.IsNullOrEmpty(projectId) ? null : projectId;
        _model = model;
        _logger = logger;
    }

    public Task OnAgentTurnEndedAsync(
        AgentEventHookContext context,
        IReadOnlyList<Message> messages,
        CancellationToken cancellationToken = default)
    {
        // 先登记 TCS，再启动写任务：保证 FlushAsync 快照时不会漏掉「已触发但尚未登记」的写入。
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending.Add(completion.Task);
        _ = WriteAsync(context, completion);
        return Task.CompletedTask;
    }

    private async Task WriteAsync(AgentEventHookContext context, TaskCompletionSource completion)
    {
        try
        {
            var evt = context.GetEvent<AgentTurnEndEvent>();
            var result = evt.Result;
            var record = TokenUsageRecord.FromTurn(
                _sessionId,
                _projectId,
                _model,
                result.Usage ?? new TokenUsage(),
                result.Rounds,
                result.DurationMs,
                result.Status == AgentStatus.Completed);
            // 不透传 hook 调用点的取消令牌：Ctrl+C 时序窗口内（turn-end 已触发、写任务未执行）
            // 若 runToken 已取消，AppendAsync 会抛 OCE 被吞，末轮行即丢——恰好绕过 FlushAsync
            // 的防丢收束。落库是持久性语义，不随 run 取消而弃写；进程硬杀丢行是 D7 已知限制。
            await _store.AppendAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // fire-and-forget 任务不允许带出未观察异常；统计失败 ≠ 会话失败。
            _logger?.LogWarning(ex, "Failed to record token usage for session {SessionId}", _sessionId);
        }
        finally
        {
            // 先移除再置完成：FlushAsync 等到完成时，任务已不在 _pending 中，不会重复等待。
            lock (_gate) _pending.Remove(completion.Task);
            completion.TrySetResult();
        }
    }

    /// <summary>
    /// 等待所有已触发的写入任务收束（幂等、不抛）。供宿主退出路径 drain。
    /// turn-end trigger 均发生于事件流消费期间，调用本方法时不再有新 trigger，故 WhenAll 快照完备。
    /// </summary>
    public async Task FlushAsync()
    {
        Task[] snapshot;
        lock (_gate) snapshot = [.. _pending];
        try
        {
            await Task.WhenAll(snapshot).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to flush token usage writes for session {SessionId}", _sessionId);
        }
    }
}
