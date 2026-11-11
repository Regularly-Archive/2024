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

        var path = GetStorePath(sessionId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var state = await JsonSerializer.DeserializeAsync<TodoListState>(
                stream, SerializerOptions, cancellationToken).ConfigureAwait(false);

            // 损坏的清单视作从未写过：宁可显示占位符，不可显示错误清单（与权限文件同一条安全直觉）
            return state is null ? null : state with
            {
                Todos = state.Todos
                    .Where(t => !string.IsNullOrWhiteSpace(t.Content))
                    .ToList()
            };
        }
        catch (JsonException)
        {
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
        ArgumentNullException.ThrowIfNull(state);

        var sessionDir = Path.Combine(_sessionsRoot, sessionId);
        Directory.CreateDirectory(sessionDir);
        var path = GetStorePath(sessionId);

        // 原子替换：先写临时文件再 Move，避免进程中断留下半截 JSON
        var tempPath = path + ".tmp";
        try
        {
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, state, SerializerOptions, cancellationToken)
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

    private string GetStorePath(string sessionId) =>
        Path.Combine(_sessionsRoot, sessionId, "todos.json");
}
