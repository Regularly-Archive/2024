using System.Text.Json.Serialization;

namespace InsightaAI.LLM.Models;

/// <summary>
/// 流式事件基类
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(StreamStartEvent), "streamStart")]
[JsonDerivedType(typeof(TextStartEvent), "textStart")]
[JsonDerivedType(typeof(TextDeltaEvent), "textDelta")]
[JsonDerivedType(typeof(TextEndEvent), "textEnd")]
[JsonDerivedType(typeof(ThinkingStartEvent), "thinkingStart")]
[JsonDerivedType(typeof(ThinkingDeltaEvent), "thinkingDelta")]
[JsonDerivedType(typeof(ThinkingEndEvent), "thinkingEnd")]
[JsonDerivedType(typeof(ToolCallStartEvent), "toolCallStart")]
[JsonDerivedType(typeof(ToolCallDeltaEvent), "toolCallDelta")]
[JsonDerivedType(typeof(ToolCallEndEvent), "toolCallEnd")]
[JsonDerivedType(typeof(CompositeStreamEvent), "composite")]
[JsonDerivedType(typeof(DoneEvent), "done")]
[JsonDerivedType(typeof(ErrorEvent), "error")]
public abstract record StreamEvent
{
    public abstract string Type { get; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// 流开始事件
/// </summary>
public sealed record StreamStartEvent : StreamEvent
{
    public override string Type => "start";
    public required string Model { get; init; }
    public required string Provider { get; init; }
}

/// <summary>
/// 文本生成开始事件
/// </summary>
public sealed record TextStartEvent : StreamEvent
{
    public override string Type => "text_start";
    public int ContentIndex { get; init; }
}

/// <summary>
/// 文本增量事件
/// </summary>
public sealed record TextDeltaEvent : StreamEvent
{
    public override string Type => "text_delta";
    public required string Delta { get; init; }
    public int ContentIndex { get; init; }
}

/// <summary>
/// 文本生成结束事件
/// </summary>
public sealed record TextEndEvent : StreamEvent
{
    public override string Type => "text_end";
    public int ContentIndex { get; init; }
}

/// <summary>
/// 思考开始事件
/// </summary>
public sealed record ThinkingStartEvent : StreamEvent
{
    public override string Type => "thinking_start";
    public int ContentIndex { get; init; }
}

/// <summary>
/// 思考增量事件
/// </summary>
public sealed record ThinkingDeltaEvent : StreamEvent
{
    public override string Type => "thinking_delta";
    public required string Delta { get; init; }
    public int ContentIndex { get; init; }
}

/// <summary>
/// 思考结束事件
/// </summary>
public sealed record ThinkingEndEvent : StreamEvent
{
    public override string Type => "thinking_end";
    public int ContentIndex { get; init; }
}

/// <summary>
/// 工具调用开始事件
/// </summary>
public sealed record ToolCallStartEvent : StreamEvent
{
    public override string Type => "toolcall_start";
    public int ContentIndex { get; init; }
    public required string ToolName { get; init; }
    public string? ToolCallId { get; init; }
}

/// <summary>
/// 工具调用参数增量事件
/// </summary>
public sealed record ToolCallDeltaEvent : StreamEvent
{
    public override string Type => "toolcall_delta";
    public int ContentIndex { get; init; }
    public required string ArgumentsDelta { get; init; }
    public ToolCallBlock? Partial { get; init; }
}

/// <summary>
/// 工具调用结束事件
/// </summary>
public sealed record ToolCallEndEvent : StreamEvent
{
    public override string Type => "toolcall_end";
    public required ToolCallBlock ToolCall { get; init; }
}

/// <summary>
/// 流完成事件（包含 Token 用量）
/// </summary>
public sealed record DoneEvent : StreamEvent
{
    public override string Type => "done";
    public required DoneReason Reason { get; init; }
    public TokenUsage? Usage { get; init; }
    public Message? Message { get; init; }
}

/// <summary>
/// 错误事件
/// </summary>
public sealed record ErrorEvent : StreamEvent
{
    public override string Type => "error";
    public required Exception Error { get; init; }
    public bool Recoverable { get; init; }
}

/// <summary>
/// 复合流事件：单个 wire chunk 展开出的多个协议事件。
/// 仅供 adapter → DefaultLlmClient 泵内部传递，泵必须展开后逐个 yield，
/// 不得透传到下游（Agent / CLI / desktop 只消费标准事件）。
/// 典型场景：Gemini functionCall 单 chunk 携带完整对象，需同时表达 Start+End
/// （对齐 OpenAIResponseAdapter 的 Start→End 合法事件序）。
/// 约定：Events 内不携带 DoneEvent（流终止语义由泵统一处理）。
/// LONG-TERM：不得持久化、不得跨进程传输——重放日志若把复合事件原样喂回
/// 消费方，将绕过泵边界产生未展开序列。
/// </summary>
public sealed record CompositeStreamEvent : StreamEvent
{
    public override string Type => "composite";
    public required IReadOnlyList<StreamEvent> Events { get; init; }
}

/// <summary>
/// 流完成原因
/// </summary>
public enum DoneReason
{
    /// <summary>正常完成</summary>
    Complete,

    /// <summary>需要执行工具调用</summary>
    ToolCalls,

    /// <summary>被停止序列中断</summary>
    Stop,

    /// <summary>达到最大 token 限制</summary>
    MaxTokens,

    /// <summary>被用户中止</summary>
    Aborted,

    /// <summary>发生错误</summary>
    Error
}
