using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Models;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Storage;

/// <summary>
/// 会话记录
/// </summary>
public class SessionRecord
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("model")]
    public string Model { get; set; } = "";

    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "";

    [JsonPropertyName("user_id")]
    public string? UserId { get; set; }

    [JsonPropertyName("work_dir")]
    public string? WorkDir { get; set; }

    [JsonPropertyName("project_id")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("parent_session_id")]
    public string? ParentSessionId { get; set; }

    [JsonPropertyName("parent_invocation_id")]
    public string? ParentInvocationId { get; set; }

    [JsonPropertyName("invocation_id")]
    public string? InvocationId { get; set; }

    [JsonPropertyName("message_count")]
    public int MessageCount { get; set; }

    [JsonPropertyName("created_at")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("updated_at")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 会话级模型选择集（primary/secondary/vision 三槽位，复用 ModelSelectionSet）。
    /// 创建会话时从全局 model_defaults 快照（copy-on-create），会话内切换只更新此字段；
    /// null = 旧记录未创建，解析时 primary 从 Model 字段映射、辅助槽位落全局（设计 §6.5）。
    /// </summary>
    [JsonPropertyName("model_overrides")]
    public ModelSelectionSet? ModelOverrides { get; set; }
}

/// <summary>
/// 消息记录 - 多态内容块
/// </summary>
public class MessageRecord
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>所属会话 ID（JSONL 序列化时忽略，由存储层管理）</summary>
    [JsonIgnore]
    public string? SessionId { get; set; }

    [JsonPropertyName("role")]
    public string Role { get; set; } = "";

    /// <summary>内容块列表（JSONL / SQLite 存储层各自序列化）</summary>
    [JsonPropertyName("content")]
    public List<ContentItem> Content { get; set; } = [];

    [JsonPropertyName("tool_call_id")]
    public string? ToolCallId { get; set; }

    [JsonPropertyName("tool_name")]
    public string? ToolName { get; set; }

    [JsonPropertyName("tool_result_state")]
    public ToolResultState? ToolResultState { get; set; }

    /// <summary>
    /// 结构化 UI 载荷（如 delegate 子代理运行明细），供 desktop 回放恢复终态卡片。
    /// 与 ToolResultState 同族——MessageRecord 顶层字段，非 Content 块内部。
    /// WhenWritingNull：其它工具 null 不写字段，messages.jsonl 逐字节不变。
    /// </summary>
    [JsonPropertyName("details")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Details { get; set; }

    /// <summary>
    /// 消息来源（stop-decision-design.md §4.6）。null 不写字段（旧记录与常规消息
    /// messages.jsonl 逐字节不变）；"system_injection" = 系统注入，渲染层据此分流。
    /// 存字符串而非枚举：JSONL/desktop 直读稳定，避免 enum 序列化形态漂移。
    /// </summary>
    [JsonPropertyName("source")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; set; }

    [JsonPropertyName("created_at")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 内容块基类（多态序列化）
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextContent), "text")]
[JsonDerivedType(typeof(ImageContent), "image")]
[JsonDerivedType(typeof(ToolCallContent), "tool_call")]
[JsonDerivedType(typeof(ToolResultContent), "tool_result")]
[JsonDerivedType(typeof(ThinkingContent), "thinking")]
public abstract record ContentItem;

/// <summary>
/// 文本内容
/// </summary>
public record TextContent : ContentItem
{
    [JsonPropertyName("text")]
    public required string Text { get; init; }
}

/// <summary>
/// 图片内容（base64 或 URL）
/// </summary>
public record ImageContent : ContentItem
{
    [JsonPropertyName("media_type")]
    public required string MediaType { get; init; } // image/png, image/jpeg

    [JsonPropertyName("data")]
    public required string Data { get; init; } // base64 or URL
}

/// <summary>
/// 工具调用内容
/// </summary>
public record ToolCallContent : ContentItem
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("arguments")]
    public string Arguments { get; init; } = "{}";
}

/// <summary>
/// 工具结果内容
/// </summary>
public record ToolResultContent : ContentItem
{
    [JsonPropertyName("tool_call_id")]
    public required string ToolCallId { get; init; }

    [JsonPropertyName("tool_name")]
    public required string ToolName { get; init; }

    [JsonPropertyName("text")]
    public string? Text { get; init; }

    [JsonPropertyName("is_error")]
    public bool IsError { get; init; }

    /// <summary>
    /// 结构化 UI 载荷（如 delegate 子代理运行明细），供 desktop 回放恢复终态卡片。
    /// WhenWritingNull：其它工具 null 不写字段，messages.jsonl 逐字节不变。
    /// 读回经 ToLlmMessage → Message.Details（不进 Content，不参与 LLM 请求）。
    /// </summary>
    [JsonPropertyName("details")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Details { get; init; }
}

/// <summary>
/// 思考过程内容
/// </summary>
public record ThinkingContent : ContentItem
{
    [JsonPropertyName("text")]
    public required string Text { get; init; }
}

/// <summary>
/// 项目注册表条目。身份为 12-hex 随机 id（生成后不变，会话经 ProjectId 引用）；
/// path 为归一化绝对路径，是可变定位属性，兼任 upsert 查找键。
/// </summary>
public sealed record ProjectRecord
{
    public required string Id { get; init; }
    public required string Path { get; init; }
    public string? Name { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

/// <summary>projects.json 文档结构。</summary>
public sealed record ProjectsFile
{
    public int Version { get; init; } = 1;
    public List<ProjectRecord> Projects { get; init; } = [];
}
