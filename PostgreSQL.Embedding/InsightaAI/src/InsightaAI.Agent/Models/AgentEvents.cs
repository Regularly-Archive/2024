using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Storage.Todos;
using InsightaAI.LLM.Models;
using System.Text.Json.Serialization;

namespace InsightaAI.Agent.Models;

/// <summary>
/// Agent 事件类型
/// </summary>
public enum AgentEventType
{
    /// <summary>Agent 已接收用户输入</summary>
    UserPrompt,

    /// <summary>Agent 开始处理一次用户输入</summary>
    TurnStart,

    /// <summary>新一轮 LLM 调用开始</summary>
    RoundStart,

    /// <summary>LLM 流式事件透传</summary>
    LlmStream,

    /// <summary>工具开始执行</summary>
    ToolStart,

    /// <summary>Execution-time progress reported by a tool.</summary>
    ToolProgress,

    /// <summary>工具执行完成</summary>
    ToolEnd,

    /// <summary>一轮结束</summary>
    RoundEnd,

    /// <summary>Agent 完成一次用户输入的处理</summary>
    TurnEnd,

    /// <summary>错误</summary>
    Error,

    /// <summary>上下文已压缩</summary>
    ContextCompacted,

    /// <summary>上下文占用快照（运行中为估算值，LLM 响应后为真实值）</summary>
    ContextUsage,

    /// <summary>会话 todo 清单已变更（write_todo 成功后发出，Todos 为变更后的全量）</summary>
    TodosChanged
}

/// <summary>
/// Agent 事件基类
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(AgentUserPromptEvent), "agentUserPrompt")]
[JsonDerivedType(typeof(AgentTurnStartEvent), "agentTurnStart")]
[JsonDerivedType(typeof(AgentRoundStartEvent), "agentRoundStart")]
[JsonDerivedType(typeof(AgentLlmStreamEvent), "agentLlmStream")]
[JsonDerivedType(typeof(AgentToolStartEvent), "agentToolStart")]
[JsonDerivedType(typeof(AgentToolProgressEvent), "agentToolProgress")]
[JsonDerivedType(typeof(AgentToolEndEvent), "agentToolEnd")]
[JsonDerivedType(typeof(AgentRoundEndEvent), "agentRoundEnd")]
[JsonDerivedType(typeof(AgentTurnEndEvent), "agentTurnEnd")]
[JsonDerivedType(typeof(AgentErrorEvent), "agentError")]
[JsonDerivedType(typeof(AgentContextCompactedEvent), "agentContextCompacted")]
[JsonDerivedType(typeof(AgentContextUsageChangedEvent), "agentContextUsageChanged")]
[JsonDerivedType(typeof(AgentTodosChangedEvent), "agentTodosChanged")]
public abstract record AgentEvent
{
    public abstract AgentEventType Type { get; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public required string AgentId { get; init; }
}

/// <summary>
/// Agent 已接收用户输入。进入 Agent 的公开事件流，是用户消息的权威事件：
/// 消费者应以本事件（而非 AgentTurnStartEvent.Input）渲染用户消息行。
/// </summary>
public sealed record AgentUserPromptEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.UserPrompt;
    public required string Input { get; init; }

    /// <summary>用户消息唯一 id（与 Message.Id/MessageRecord.Id 同源），供跨源（事件流/历史种子）精确判重；旧版生产者为 null。</summary>
    public string? MessageId { get; init; }
}

/// <summary>
/// Agent Turn 开始事件
/// </summary>
public sealed record AgentTurnStartEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.TurnStart;
    public required string AgentName { get; init; }
    public required string Model { get; init; }

    /// <summary>本次 Turn 的用户输入文本（多模态输入时仅为文本部分）；宿主可直接用于渲染用户消息行。</summary>
    public required string Input { get; init; }
}

/// <summary>
/// 轮次开始事件
/// </summary>
public sealed record AgentRoundStartEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.RoundStart;
    public int Round { get; init; }
}

/// <summary>
/// LLM 流式事件透传
/// </summary>
public sealed record AgentLlmStreamEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.LlmStream;
    public required StreamEvent StreamEvent { get; init; }
}

/// <summary>
/// 工具开始执行事件
/// </summary>
public sealed record AgentToolStartEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.ToolStart;
    public required string ToolCallId { get; init; }
    public required string ToolName { get; init; }
    public required string Arguments { get; init; }
}

/// <summary>
/// Tool execution progress visible to UI observers only. It is never persisted to conversation
/// history or written to the Agent event log.
/// </summary>
public sealed record AgentToolProgressEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.ToolProgress;
    public required string ToolCallId { get; init; }
    public required string ToolName { get; init; }
    public required ToolProgressUpdate Progress { get; init; }
}

/// <summary>
/// 工具执行完成事件
/// </summary>
public sealed record AgentToolEndEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.ToolEnd;
    public required string ToolCallId { get; init; }
    public required string ToolName { get; init; }
    public bool IsError { get; init; }
    public string? ResultPreview { get; init; }

    /// <summary>完整结果的 artifact 引用（结果过大落盘时非空），供终端展示回查入口。</summary>
    public ToolResultArtifactInfo? Artifact { get; init; }

    /// <summary>
    /// 结构化 UI 载荷（ToolResult.Details 透传，如 delegate 的子代理运行明细）。桌面
    /// event-mapper 原样放入 tool_execution_end.result.details，reducer 按
    /// extractSubagentRuns 契约通用检测点亮 SubagentRunCard——mapper 不含工具知识。
    /// 不进模型上下文（与 ResultPreview 的正文带宽 S1-1 正交）。
    /// </summary>
    public object? Details { get; init; }
}

/// <summary>
/// 轮次结束事件
/// </summary>
public sealed record AgentRoundEndEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.RoundEnd;
    public int Round { get; init; }
    public bool HasToolCalls { get; init; }
}

/// <summary>
/// Agent Turn 结束事件
/// </summary>
public sealed record AgentTurnEndEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.TurnEnd;
    public required AgentResult Result { get; init; }
}

/// <summary>
/// Agent 错误事件
/// </summary>
public sealed record AgentErrorEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.Error;
    public required string ErrorMessage { get; init; }
    public bool Recoverable { get; init; }
}

/// <summary>
/// 上下文压缩事件
/// </summary>
public sealed record AgentContextCompactedEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.ContextCompacted;
    public required string Strategy { get; init; }
    public int PreCompactTokens { get; init; }
    public int PostCompactTokens { get; init; }
    public int PreCompactMessages { get; init; }
    public int PostCompactMessages { get; init; }
    /// <summary>触发本次压缩的阈值比例（占可用输入上下文）；多策略合并时取最小值。null 表示未知。</summary>
    public double? CompactThreshold { get; init; }

    /// <summary>压缩后的消息列表（用于同步到 Session）</summary>
    public Message[]? CompactedMessages { get; init; }
}

/// <summary>
/// 上下文占用快照。混合口径：运行中（每轮 LLM 请求前）为消息列表字符估算值；
/// LLM 响应完成后为 API 真实值（usage.input + output，即响应后的当前占用）。
/// 分母为预算口径（MaxContextTokens − ReservedForOutput），与 compaction 三级阈值同源。
/// </summary>
public sealed record AgentContextUsageChangedEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.ContextUsage;

    /// <summary>当前上下文占用 token 数。
    /// IsEstimated=true 时为消息列表字符估算值；false 时为 LLM API 返回的真实值（usage.input + usage.output）。</summary>
    public int ContextTokens { get; init; }

    /// <summary>来源标志：true = 运行中估算；false = 响应后真实校准</summary>
    public bool IsEstimated { get; init; }

    /// <summary>可用输入预算（MaxContextTokens − ReservedForOutput）</summary>
    public int AvailableInputTokens { get; init; }

    /// <summary>最大上下文窗口</summary>
    public int MaxContextTokens { get; init; }

    /// <summary>已用预算百分比（0-100）；预算 ≤ 0（配置错误场景）时兜底 0</summary>
    public double UsageRatio => AvailableInputTokens > 0
        ? Math.Round((double)ContextTokens / AvailableInputTokens * 100, 2)
        : 0;
}

/// <summary>
/// 会话 todo 清单已变更（#35 路线 D+）。write_todo 成功落盘 todos.json 后由工具发出，
/// Todos 为变更后的完整清单（整表替换语义，消费端直接整表赋值，无需回读文件）。
/// </summary>
public sealed record AgentTodosChangedEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.TodosChanged;

    /// <summary>变更后的完整清单（last-write-wins 全量，非增量）。</summary>
    public required IReadOnlyList<TodoItem> Todos { get; init; }

    /// <summary>触发本次变更的 tool call id（todos.json 锚点同源）。</summary>
    public string? ToolCallId { get; init; }
}
