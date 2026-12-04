using System.Text.Json;
using System.Text.Json.Serialization;

namespace InsightaAI.Agent.Storage.Todos;

/// <summary>Todo 条目状态（三态，整表替换协议）。</summary>
public enum TodoStatus
{
    Pending,
    InProgress,
    Completed
}

/// <summary>
/// TodoStatus 的 JSON 转换器：写 = <see cref="TodoStatusWire.ToWire"/>（协议 snake_case），
/// 读 = <see cref="TodoStatusWire.TryFromWire"/> 宽松解析（大小写/连字符变体）。
/// 仅供宿主在 JsonSerializerOptions.Converters 中**显式注册**（如 run 协议
/// RunJsonlWriter.CreateJsonOptions，须排在 JsonStringEnumConverter 之前——列表内先注册者先认领）；
/// 不挂 enum attribute：实测类型级 attribute 未生效于 run 协议序列化路径（.NET 9，根因待查）。
/// todos.json 文件 DTO 存的是字符串映射，不经过本转换器。
/// </summary>
/// <remarks>
/// 未知状态值的选择：**宽进**（回落 Pending）而不是抛 <see cref="JsonException"/>。
/// 理由是消费场景——本转换器只用于 run 协议的事件往返与消息回放，这些数据可能来自
/// 更新/更旧的内核（未来新增状态如 blocked）；让整条事件反序列化失败会连带丢掉同一帧里
/// 的 toolCallId 与全量清单，代价远大于把一个条目降级为 pending。
/// 需要严格校验的入口（写盘、工具参数、todos.json 读取）统一走
/// <see cref="TodoStatusWire.TryFromWire"/> 并显式决定丢弃策略，不用本转换器。
/// </remarks>
public sealed class TodoStatusJsonConverter : JsonConverter<TodoStatus>
{
    /// <inheritdoc />
    public override TodoStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        return TodoStatusWire.TryFromWire(value, out var status)
            ? status
            : TodoStatus.Pending;
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, TodoStatus value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToWire());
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
