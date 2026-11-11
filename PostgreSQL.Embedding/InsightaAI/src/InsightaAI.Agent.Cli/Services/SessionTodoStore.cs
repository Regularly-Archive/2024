using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Storage;

namespace InsightaAI.Agent.Cli.Services;

/// <summary>
/// 会话 todo 清单的文件实现（~/.insighta/sessions/{sessionId}/todos.json）。
/// 与 <see cref="SessionToolPermissionStore"/> 同族：全量快照 + 原子替换写入，
/// 并发写入时最后写者获胜（与整表替换协议的 last-write-wins 语义天然一致，无需加锁）。
/// </summary>
public sealed class SessionTodoStore : ITodoStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _sessionsRoot;

    /// <param name="sessionsRoot">会话根目录；测试可注入临时目录，默认 ~/.insighta/sessions。</param>
    public SessionTodoStore(string? sessionsRoot = null)
    {
        _sessionsRoot = sessionsRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".insighta", "sessions");
    }

    /// <inheritdoc />
    public async Task<TodoListState?> LoadAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        EnsureSafeSessionId(sessionId);

        var path = GetStorePath(sessionId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var fileState = await JsonSerializer.DeserializeAsync<TodoFileState>(
                stream, SerializerOptions, cancellationToken).ConfigureAwait(false);

            if (fileState?.Todos is not { Count: > 0 } fileItems)
            {
                // 缺失 todos 数组 = 损坏回落"从未写过"；空数组 = 显式清空（保留为空清单语义）
                return fileState is null
                    ? null
                    : new TodoListState { Todos = [], UpdatedAt = fileState.UpdatedAt, ToolCallId = fileState.ToolCallId };
            }

            var items = new List<TodoItem>(fileItems.Count);
            foreach (var fileItem in fileItems)
            {
                if (string.IsNullOrWhiteSpace(fileItem.Content))
                {
                    continue; // 空内容条目丢弃
                }

                // status 解析失败的条目丢弃：错误状态比缺条目更有害（宁可占位不可错误清单）
                if (!TodoStatusWire.TryFromWire(fileItem.Status, out var status))
                {
                    continue;
                }

                items.Add(new TodoItem { Content = fileItem.Content.Trim(), Status = status });
            }

            return new TodoListState
            {
                Todos = items,
                UpdatedAt = fileState.UpdatedAt,
                ToolCallId = fileState.ToolCallId
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // 损坏或不可读的清单视作从未写过：宁可显示占位符，不可显示错误清单（与权限文件同一条安全直觉）
            return null;
        }
    }

    /// <inheritdoc />
    public async Task SaveAsync(
        string sessionId,
        TodoListState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        EnsureSafeSessionId(sessionId);
        ArgumentNullException.ThrowIfNull(state);

        var sessionDir = Path.Combine(_sessionsRoot, sessionId);
        Directory.CreateDirectory(sessionDir);
        var path = GetStorePath(sessionId);

        var fileState = TodoFileState.FromDomain(state);

        // 原子替换：先写临时文件再 Move，避免进程中断留下半截 JSON。
        // 临时名带 GUID：同一会话被两个进程并发写（chat + run、desktop 双开）时不会
        // 互相踩同一个 .tmp（File.Move 只保证目标原子，不保证临时文件唯一）。
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, fileState, SerializerOptions, cancellationToken)
                    .ConfigureAwait(false);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
                // 清理失败无害；临时文件不会影响读取路径
            }
        }
    }

    /// <summary>
    /// sessionId 直接拼进路径，必须来自受控输入：run 协议的 --session / desktop IPC
    /// 可传任意字符串，"../.." 会把 todos.json 写到会话根目录之外。
    /// </summary>
    private static void EnsureSafeSessionId(string sessionId)
    {
        if (!SessionPathGuard.IsSafeSegment(sessionId))
        {
            throw new ArgumentException(
                $"Session id '{sessionId}' is not a safe path segment.", nameof(sessionId));
        }
    }

    private string GetStorePath(string sessionId) =>
        Path.Combine(_sessionsRoot, sessionId, "todos.json");

    // —— 文件 DTO：todos.json 的落盘格式契约（desktop 直读），与领域模型解耦 ——

    private sealed class TodoFileState
    {
        [JsonPropertyName("version")]
        public int Version { get; init; } = 1;

        [JsonPropertyName("todos")]
        public List<TodoFileItem> Todos { get; init; } = [];

        [JsonPropertyName("updatedAt")]
        public DateTimeOffset UpdatedAt { get; init; }

        [JsonPropertyName("toolCallId")]
        public string? ToolCallId { get; init; }

        public static TodoFileState FromDomain(TodoListState state) => new()
        {
            Version = state.Version,
            Todos = state.Todos.Select(t => new TodoFileItem
            {
                Content = t.Content,
                Status = t.Status.ToWire()
            }).ToList(),
            UpdatedAt = state.UpdatedAt,
            ToolCallId = state.ToolCallId
        };
    }

    private sealed class TodoFileItem
    {
        [JsonPropertyName("content")]
        public string Content { get; init; } = "";

        [JsonPropertyName("status")]
        public string Status { get; init; } = "pending";
    }
}
