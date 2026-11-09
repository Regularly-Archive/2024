using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Storage;

/// <summary>
/// JSONL 格式消息存储 - 适合 CLI 单用户场景
///
/// 目录结构:
///   basePath/
///     sessions.jsonl          # 会话索引
///     {sessionId}/
///       messages.jsonl        # 消息记录
///
/// 并发说明:
///   sessions.jsonl 的写入通过跨进程 FileMutex 串行化（多个 Insighta 实例可同时运行），
///   重写采用"临时文件 + 原子替换"，避免截断重写在崩溃/冲突时损坏索引；
///   单条追加与读取叠加 FileIoRetry，兜住外部进程的短暂文件占用。
/// </summary>
public class JsonlMessageStorage : IMessageStorage
{
    private readonly string _basePath;
    private readonly FileMutex _fileLock;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public JsonlMessageStorage(string? basePath = null)
    {
        _basePath = basePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".insighta",
            "sessions"
        );
        Directory.CreateDirectory(_basePath);
        _fileLock = new FileMutex(GetSessionsFilePath());
    }

    public Task<SessionRecord> CreateSessionAsync(string model, string provider, string? title = null, string? userId = null, string? workDir = null, string? parentSessionId = null, string? parentInvocationId = null, string? invocationId = null, string? projectId = null, ModelSelectionSet? modelOverrides = null)
    {
        var session = new SessionRecord
        {
            Model = model,
            Provider = provider,
            Title = title,
            UserId = userId,
            WorkDir = workDir,
            ProjectId = projectId,
            ParentSessionId = parentSessionId,
            ParentInvocationId = parentInvocationId,
            InvocationId = invocationId,
            ModelOverrides = modelOverrides
        };

        return _fileLock.RunAsync(() =>
        {
            AppendLine(GetSessionsFilePath(), JsonSerializer.Serialize(session, JsonOptions));

            // 创建会话目录
            var sessionDir = GetSessionDir(session.Id);
            Directory.CreateDirectory(sessionDir);

            return session;
        });
    }

    public async Task<SessionRecord?> GetSessionAsync(string sessionId)
    {
        var sessions = await ReadAllSessionsAsync();
        return sessions.FirstOrDefault(s => s.Id == sessionId);
    }

    public async Task<SessionRecord?> GetMainSessionAsync(string sessionId)
    {
        var sessions = await ReadAllSessionsAsync();
        return sessions.FirstOrDefault(s =>
            s.Id == sessionId && string.IsNullOrWhiteSpace(s.ParentSessionId));
    }

    public async Task<List<SessionRecord>> GetSessionsAsync(string? userId = null, int offset = 0, int limit = 50)
    {
        var sessions = await ReadAllSessionsAsync();

        sessions = sessions
            .Where(s => string.IsNullOrWhiteSpace(s.ParentSessionId))
            .ToList();

        if (!string.IsNullOrEmpty(userId))
        {
            sessions = sessions.Where(s => s.UserId == userId).ToList();
        }

        return sessions
            .OrderByDescending(s => s.UpdatedAt)
            .Skip(offset)
            .Take(limit)
            .ToList();
    }

    public async Task<SessionRecord?> GetLastSessionForWorkDirAsync(string workDir)
    {
        var sessions = await ReadAllSessionsAsync();
        return sessions
            .Where(s => PathNormalizer.Matches(s.WorkDir, workDir) && string.IsNullOrWhiteSpace(s.ParentSessionId))
            .OrderByDescending(s => s.UpdatedAt)
            .FirstOrDefault();
    }

    public Task UpdateSessionAsync(SessionRecord session)
    {
        return _fileLock.RunAsync(() =>
        {
            var sessions = ReadAllSessions();
            var index = sessions.FindIndex(s => s.Id == session.Id);

            if (index >= 0)
            {
                sessions[index] = session;
                WriteAllSessions(sessions);
            }
        });
    }

    public Task UpdateSessionTitleAsync(string sessionId, string title)
    {
        return _fileLock.RunAsync(() =>
        {
            var sessions = ReadAllSessions();
            var session = sessions.FirstOrDefault(s => s.Id == sessionId);
            if (session != null)
            {
                session.Title = title;
                session.UpdatedAt = DateTime.UtcNow;
                WriteAllSessions(sessions);
            }
        });
    }

    public async Task DeleteSessionAsync(string sessionId)
    {
        await _fileLock.RunAsync(() =>
        {
            // 先删目录再删索引：目录删除失败时保留索引条目并抛出，
            // 避免"索引没了、目录还在"的孤儿残留（宁可留下可删除的活会话，
            // 也不留无索引的野目录）。删除失败通常由文件占用引起
            //（如仍在退出的 run 进程持句柄），关闭占用方后重试即可。
            var sessionDir = GetSessionDir(sessionId);
            if (Directory.Exists(sessionDir))
            {
                try
                {
                    Directory.Delete(sessionDir, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException(
                        $"Failed to delete session directory '{sessionDir}'; session remains registered. " +
                        "Close any process using the session and retry.", ex);
                }
            }

            // 从索引中移除
            var sessions = ReadAllSessions();
            sessions = sessions.Where(s => s.Id != sessionId).ToList();
            WriteAllSessions(sessions);
        });
    }

    public Task AddMessageAsync(string sessionId, MessageRecord message)
    {
        var messagesFile = GetMessagesFilePath(sessionId);
        return _fileLock.RunAsync(() =>
        {
            // 追加消息（与索引更新同锁，避免与其他实例的写入交错）
            AppendLine(messagesFile, JsonSerializer.Serialize(message, JsonOptions));

            // 更新会话消息计数
            var sessions = ReadAllSessions();
            var session = sessions.FirstOrDefault(s => s.Id == sessionId);
            if (session != null)
            {
                session.MessageCount++;
                session.UpdatedAt = DateTime.UtcNow;
                WriteAllSessions(sessions);
            }
        });
    }

    public Task<List<MessageRecord>> GetMessagesAsync(string sessionId, int? limit = null)
    {
        return Task.Run(() =>
        {
            var messagesFile = GetMessagesFilePath(sessionId);
            if (!File.Exists(messagesFile))
                return new List<MessageRecord>();

            var messages = ReadJsonl<MessageRecord>(messagesFile);

            if (limit.HasValue)
            {
                messages = messages.TakeLast(limit.Value).ToList();
            }

            return messages;
        });
    }

    public Task ClearMessagesAsync(string sessionId)
    {
        var messagesFile = GetMessagesFilePath(sessionId);
        return _fileLock.RunAsync(() =>
        {
            // 清空消息文件
            FileIoRetry.Run(() => File.WriteAllText(messagesFile, ""));

            // 重置会话消息计数（在同一锁内完成）
            var sessions = ReadAllSessions();
            var session = sessions.FirstOrDefault(s => s.Id == sessionId);
            if (session != null)
            {
                session.MessageCount = 0;
                session.UpdatedAt = DateTime.UtcNow;
                WriteAllSessions(sessions);
            }
        });
    }

    // --- 私有方法 ---

    private string GetSessionsFilePath() => Path.Combine(_basePath, "sessions.jsonl");

    private string GetSessionDir(string sessionId) => Path.Combine(_basePath, sessionId);

    /// <inheritdoc />
    string? IMessageStorage.GetSessionDirectory(string sessionId) => GetSessionDir(sessionId);

    private string GetMessagesFilePath(string sessionId) => Path.Combine(GetSessionDir(sessionId), "messages.jsonl");

    private Task<List<SessionRecord>> ReadAllSessionsAsync() => Task.Run(ReadAllSessions);

    private List<SessionRecord> ReadAllSessions() => ReadJsonl<SessionRecord>(GetSessionsFilePath());

    /// <summary>
    /// 读取 JSONL 文件。以 FileShare.ReadWrite | FileShare.Delete 打开，
    /// 不阻塞其他实例的追加/原子替换。
    /// </summary>
    private static List<T> ReadJsonl<T>(string path)
    {
        return FileIoRetry.Run(() =>
        {
            if (!File.Exists(path))
                return new List<T>();

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);

            var records = new List<T>();
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                records.Add(JsonSerializer.Deserialize<T>(line, JsonOptions)!);
            }
            return records;
        });
    }

    /// <summary>
    /// 向 JSONL 文件追加一行。
    /// </summary>
    private static void AppendLine(string path, string line)
    {
        FileIoRetry.Run(() =>
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(line);
        });
    }

    /// <summary>
    /// 重写会话索引：写临时文件后原子替换，避免截断重写在崩溃/冲突时损坏索引。
    /// 仅可在持有 FileMutex 时调用。
    /// </summary>
    private void WriteAllSessions(List<SessionRecord> sessions)
    {
        var sessionsFile = GetSessionsFilePath();
        var lines = sessions.Select(s => JsonSerializer.Serialize(s, JsonOptions)).ToList();
        FileIoRetry.Run(() =>
        {
            var tempFile = sessionsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(tempFile, lines);
                File.Move(tempFile, sessionsFile, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempFile))
                    File.Delete(tempFile);
            }
            return true;
        });
    }
}
