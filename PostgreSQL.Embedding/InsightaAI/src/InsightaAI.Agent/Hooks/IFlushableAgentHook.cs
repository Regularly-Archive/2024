namespace InsightaAI.Agent.Hooks;

/// <summary>
/// 需要在宿主退出路径收束后台工作的 Agent 事件钩子（如 turn-end fire-and-forget 写入收尾）。
/// 宿主通过 <see cref="Agent.FlushAgentEventHooksAsync"/> 统一 drain；实现必须幂等且不抛。
/// </summary>
public interface IFlushableAgentHook : IAgentEventHook
{
    Task FlushAsync();
}
