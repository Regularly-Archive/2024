namespace InsightaAI.Agent.Context.SystemPrompt;

/// <summary>
/// Todo 清单注入 System Prompt 的策略。
/// </summary>
public enum TodoInjectionStrategy
{
    /// <summary>
    /// 始终注入：Turn 开始时读一次 todos.json，快照注入 Layer 4E，Turn 内所有轮复用。
    /// 跨轮前缀稳定、对 prefix cache 友好；代价是每 Turn 都付清单本体 token。
    /// </summary>
    Always = 0,

    /// <summary>
    /// 按需注入：默认只注入一行指引（未完成条数 + 调用方式），不注入清单本体；
    /// 清单本体随 <c>todo_write</c> 的工具结果回显进入消息流。
    /// 本 Turn 尚未发生 todo 变更时才注入完整快照——一旦模型写过清单，
    /// 回显即权威态，后续轮次不再重复注入，避免同一清单在上下文出现两份。
    /// </summary>
    OnDemand = 1
}
