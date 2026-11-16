namespace InsightaAI.LLM.Models;

using System.Text.Json.Serialization;

/// <summary>
/// 对话消息
/// </summary>
public sealed record Message
{
    /// <summary>消息唯一标识（12 位，与 MessageRecord.Id 同格式）；事件/持久化/恢复共用，跨源判重依据。</summary>
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>消息角色</summary>
    public required MessageRole Role { get; init; }

    /// <summary>消息内容 (单个文本或多个内容块)</summary>
    public required ContentBlock[] Content { get; init; }

    /// <summary>工具调用 ID (仅 ToolResult 角色使用)</summary>
    public string? ToolCallId { get; init; }

    /// <summary>工具名称 (仅 ToolResult 角色使用)</summary>
    public string? ToolName { get; init; }

    /// <summary>工具结果的结构化生命周期状态。</summary>
    public ToolResultState? ToolResultState { get; init; }

    /// <summary>
    /// 结构化 UI 载荷（如 delegate 的子代理运行明细）。与 ToolResultState 同族——非 Content
    /// 属性，不参与 LLM 请求序列化（适配器只取 Role+Content）。生命周期随 Message：压缩
    /// with 表达式 / 原引用保留时 Details 保留，消息被丢弃/替代时随之销毁。
    /// 落盘经 ToMessageRecord → MessageRecord.Details；读回经 ToLlmMessage → 此属性。
    /// [JsonIgnore] 纵深防御：即使 naive 全对象序列化也不泄漏到 LLM 请求。
    /// </summary>
    [JsonIgnore]
    public object? Details { get; init; }

    /// <summary>时间戳</summary>
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// 从纯文本创建用户消息
    /// </summary>
    public static Message FromUser(string text) => new()
    {
        Role = MessageRole.User,
        Content = [new TextBlock { Text = text }]
    };

    /// <summary>
    /// 从纯文本创建系统消息
    /// </summary>
    public static Message FromSystem(string text) => new()
    {
        Role = MessageRole.System,
        Content = [new TextBlock { Text = text }]
    };

    /// <summary>
    /// 从纯文本创建助手消息
    /// </summary>
    public static Message FromAssistant(string text) => new()
    {
        Role = MessageRole.Assistant,
        Content = [new TextBlock { Text = text }]
    };

    /// <summary>
    /// 创建工具结果消息
    /// </summary>
    public static Message FromToolResult(string toolCallId, string toolName, ContentBlock[] content, bool isError = false) => new()
    {
        Role = MessageRole.ToolResult,
        ToolCallId = toolCallId,
        ToolName = toolName,
        Content = content
    };

    /// <summary>
    /// 获取消息中的纯文本内容
    /// </summary>
    public string GetTextContent()
    {
        var texts = Content
            .OfType<TextBlock>()
            .Select(b => b.Text);
        return string.Join("", texts);
    }

    /// <summary>
    /// 获取消息中的工具调用
    /// </summary>
    public ToolCallBlock[] GetToolCalls()
    {
        return Content
            .OfType<ToolCallBlock>()
            .ToArray();
    }

    /// <summary>
    /// 检查是否包含工具调用
    /// </summary>
    public bool HasToolCalls => Content.Any(c => c is ToolCallBlock);
}
