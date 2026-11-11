using System.Text.Json.Serialization;

namespace InsightaAI.Agent.Storage;

/// <summary>Todo 条目状态（三态，整表替换协议）。</summary>
public enum TodoStatus
{
    Pending,
    InProgress,
    Completed
}

/// <summary>单条待办（刻意极简：无 id / priority / activeForm，整表替换 + last-write-wins 不需要稳定身份）。</summary>
public sealed record TodoItem
{
    [JsonPropertyName("content")]
    public required string Content { get; init; }

    /// <summary>字符串形式序列化（todos.json 由 desktop 直接读取，状态必须人可读）。</summary>
    [JsonPropertyName("status")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TodoStatus Status { get; init; } = TodoStatus.Pending;
}

/// <summary>
/// 会话 todo 清单的完整状态（todos.json 的领域投影）。
/// null（文件不存在/损坏）= 从未写过，与显式空清单区分。
/// </summary>
public sealed record TodoListState
{
    [JsonPropertyName("version")]
    public int Version { get; init; } = 1;

    [JsonPropertyName("todos")]
    public IReadOnlyList<TodoItem> Todos { get; init; } = [];

    /// <summary>最后更新的 UTC 时间。</summary>
    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// 触发本次变更的 tool call id（MessageRecord.ToolCallId 同源）。工具执行时 tool message 尚未生成，
    /// 用 ToolCallId 而非消息 id 做回放锚点——desktop 据此对齐"这次变更对应哪条消息"。
    /// </summary>
    [JsonPropertyName("toolCallId")]
    public string? ToolCallId { get; init; }
}

/// <summary>
/// 会话 todo 清单的持久化契约（sessions/{id}/todos.json）。
/// 实现必须：原子替换写入；文件缺失/损坏回落为 null（宁可占位不可错误清单）；
/// 无锁并发语义为 last-writer-wins，与整表替换协议天然一致。
/// </summary>
public interface ITodoStore
{
    /// <summary>读取当前清单；null 表示从未写过（含文件损坏回落）。</summary>
    Task<TodoListState?> LoadAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>整表覆盖保存。</summary>
    Task SaveAsync(string sessionId, TodoListState state, CancellationToken cancellationToken = default);
}
