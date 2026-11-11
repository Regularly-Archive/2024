namespace InsightaAI.Agent.Storage;

/// <summary>Todo 条目状态（三态，整表替换协议）。</summary>
public enum TodoStatus
{
    Pending,
    InProgress,
    Completed
}

/// <summary>
/// TodoStatus 与协议字符串（pending / in_progress / completed）的互转。
/// 文件与事件载荷统一使用协议字符串；转换放领域侧，存储 DTO 与工具校验共享同一实现。
/// </summary>
public static class TodoStatusWire
{
    public static string ToWire(this TodoStatus status) => status switch
    {
        TodoStatus.InProgress => "in_progress",
        TodoStatus.Completed => "completed",
        _ => "pending"
    };

    /// <summary>宽松解析：接受大小写与连字符变体；未知值返回 false（调用方决定丢弃或回落）。</summary>
    public static bool TryFromWire(string? value, out TodoStatus status)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "pending":
                status = TodoStatus.Pending;
                return true;
            case "in_progress":
            case "inprogress":
            case "in-progress":
                status = TodoStatus.InProgress;
                return true;
            case "completed":
                status = TodoStatus.Completed;
                return true;
            default:
                status = TodoStatus.Pending;
                return false;
        }
    }
}

/// <summary>单条待办（刻意极简：无 id / priority / activeForm，整表替换 + last-write-wins 不需要稳定身份）。文件序列化由存储 DTO 承担。</summary>
public sealed record TodoItem
{
    public required string Content { get; init; }

    public TodoStatus Status { get; init; } = TodoStatus.Pending;
}

/// <summary>
/// 会话 todo 清单的完整状态（todos.json 的领域投影）。
/// null（文件不存在/损坏）= 从未写过，与显式空清单区分。
/// </summary>
public sealed record TodoListState
{
    public int Version { get; init; } = 1;

    public IReadOnlyList<TodoItem> Todos { get; init; } = [];

    /// <summary>最后更新的 UTC 时间。</summary>
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// 触发本次变更的 tool call id（MessageRecord.ToolCallId 同源）。工具执行时 tool message 尚未生成，
    /// 用 ToolCallId 而非消息 id 做回放锚点——desktop 据此对齐"这次变更对应哪条消息"。
    /// </summary>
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
