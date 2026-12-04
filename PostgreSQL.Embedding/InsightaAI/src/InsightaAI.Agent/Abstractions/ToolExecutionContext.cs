using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Abstractions;

/// <summary>
/// 工具执行上下文
/// </summary>
public sealed record ToolExecutionContext
{
    /// <summary>Agent ID</summary>
    public required string AgentId { get; init; }

    /// <summary>工具调用 ID</summary>
    public required string ToolCallId { get; init; }

    /// <summary>会话 ID</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Host-injected current project identity (P5 memory project internalization). Tools
    /// such as save_memory use it to attribute project/reference memories automatically;
    /// null means no project context (global/personal memory).
    /// </summary>
    public string? ProjectId { get; init; }

    /// <summary>Display name paired with <see cref="ProjectId"/>.</summary>
    public string? ProjectName { get; init; }

    /// <summary>
    /// Host-injected current user identity. Tools that attribute data to a user
    /// (memory tools) read it at execution time instead of receiving it via
    /// constructor injection. Availability is the host identity layer's
    /// responsibility — tools do not guard against null.
    /// </summary>
    public string? UserId { get; init; }

    /// <summary>取消令牌</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// Best-effort progress reporter for this tool call. Progress is visible to event consumers
    /// only; it is not added to the LLM conversation or the final tool result.
    /// </summary>
    public IToolProgressReporter Progress { get; init; } = NullToolProgressReporter.Instance;

    /// <summary>
    /// 一等事件发射器（可选）：工具可向事件流发布权威变更事件（如 write_todo 的 AgentTodosChangedEvent）。
    /// 发射为 fire-and-forget（channel 满/关闭时丢弃）；null 表示工具运行在 Agent 管线之外。
    /// </summary>
    public IToolEventEmitter? Events { get; init; }

    /// <summary>
    /// 服务提供者（可选，Tool/ToolHook 可按需解析 Agent 级扩展服务）。
    /// 该 Provider 不提供 Scoped 生命周期语义；仅应解析 Singleton 或 Transient 服务。
    /// </summary>
    public IServiceProvider? Services { get; init; }
}

/// <summary>
/// 工具执行结果
/// </summary>
public sealed record ToolResult
{
    /// <summary>JSON 序列化选项</summary>
    private static readonly System.Text.Json.JsonSerializerOptions DefaultJsonOptions = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>结果内容</summary>
    public required ContentBlock[] Content { get; init; }

    /// <summary>是否为错误</summary>
    public bool IsError { get; init; }

    /// <summary>工具执行层产出的元数据（遥测层消费，如 MCP server name/description/transport）</summary>
    public IReadOnlyDictionary<string, object?>? Metadata { get; init; }

    /// <summary>
    /// 结构化 UI 载荷（如 delegate 的子代理运行明细），经 AgentToolEndEvent.Details 透传给
    /// 桌面事件通道。硬约束：**不进模型上下文**——LLM 三条路径（当轮消息、messages.jsonl、
    /// 回放投影）均为显式字段构造，Details 按构造排除；也因此不受投影与脱敏管辖，载荷必须是
    /// 框架事实（id/路径/计数），不得携带用户敏感内容。与 Metadata 分工：Details 给 UI，
    /// Metadata 给遥测。
    /// </summary>
    public object? Details { get; init; }

    /// <summary>
    /// 从纯文本创建成功结果
    /// </summary>
    public static ToolResult FromText(string text) => new()
    {
        Content = [new TextBlock { Text = text }]
    };

    /// <summary>
    /// 从对象创建成功结果（序列化为 JSON）
    /// </summary>
    public static ToolResult From<T>(T obj) => new()
    {
        Content = [new TextBlock { Text = System.Text.Json.JsonSerializer.Serialize(obj, DefaultJsonOptions) }]
    };

    /// <summary>
    /// 创建错误结果
    /// </summary>
    public static ToolResult FromError(string error) => new()
    {
        Content = [new TextBlock { Text = error }],
        IsError = true
    };
}
