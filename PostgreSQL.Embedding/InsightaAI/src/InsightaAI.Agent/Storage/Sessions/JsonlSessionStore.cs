using System.Text.Json;
using InsightaAI.Agent.Common;
using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Storage.Sessions;

/// <summary>
/// sessions.jsonl 会话索引存储（session-storage-sqlite-design §3.1）。
/// 只管 SessionRecord 索引：跨进程 FileMutex 串行化 + 临时文件原子替换；
/// 不触碰消息正文与会话目录（目录归 ISessionDirectoryProvider，编排归 SessionManager）。
/// </summary>
public class JsonlSessionStore : ISessionStore
{
    private readonly string _basePath;
    private readonly FileMutex _fileLock;

    public JsonlSessionStore(string? basePath = null)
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
            JsonlFileIo.AppendLine(GetSessionsFilePath(), JsonSerializer.Serialize(session, JsonlFileIo.JsonOptions));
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
                // created_at 是不变属性（契约：Update 不覆盖创建时间，pi M1 spec 化）——
                // 保留库内值，忽略调用方传入值。与 SqliteSessionStore 的 UPDATE 列表口径一致。
                session.CreatedAt = sessions[index].CreatedAt;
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

    /// <summary>仅删除索引行。目录删除由 ISessionDirectoryProvider 负责，编排归 SessionManager。</summary>
    public Task DeleteSessionAsync(string sessionId)
    {
        return _fileLock.RunAsync(() =>
        {
            var sessions = ReadAllSessions();
            sessions = sessions.Where(s => s.Id != sessionId).ToList();
            WriteAllSessions(sessions);
        });
    }

    public Task RecordMessagesAppendedAsync(string sessionId, int delta)
    {
        if (delta <= 0)
            return Task.CompletedTask;

        return _fileLock.RunAsync(() =>
        {
            var sessions = ReadAllSessions();
            var session = sessions.FirstOrDefault(s => s.Id == sessionId);
            if (session != null)
            {
                session.MessageCount += delta;
                session.UpdatedAt = DateTime.UtcNow;
                WriteAllSessions(sessions);
            }
        });
    }

    public Task RecordMessagesClearedAsync(string sessionId)
    {
        return _fileLock.RunAsync(() =>
        {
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

    /// <summary>批量替换后的计数校正（一次索引写）：文件内容恰为替换后的记录集合。</summary>
    public Task RecordMessagesReplacedAsync(string sessionId, int totalCount)
    {
        return _fileLock.RunAsync(() =>
        {
            var sessions = ReadAllSessions();
            var session = sessions.FirstOrDefault(s => s.Id == sessionId);
            if (session != null)
            {
                session.MessageCount = totalCount;
                session.UpdatedAt = DateTime.UtcNow;
                WriteAllSessions(sessions);
            }
        });
    }

    // --- 私有方法 ---

    private string GetSessionsFilePath() => Path.Combine(_basePath, "sessions.jsonl");

    private Task<List<SessionRecord>> ReadAllSessionsAsync() => Task.Run(ReadAllSessions);

    private List<SessionRecord> ReadAllSessions() => JsonlFileIo.ReadJsonl<SessionRecord>(GetSessionsFilePath());

    /// <summary>
    /// 重写会话索引：写临时文件后原子替换，避免截断重写在崩溃/冲突时损坏索引。
    /// 仅可在持有 FileMutex 时调用。
    /// </summary>
    private void WriteAllSessions(List<SessionRecord> sessions)
    {
        var sessionsFile = GetSessionsFilePath();
        var lines = sessions.Select(s => JsonSerializer.Serialize(s, JsonlFileIo.JsonOptions)).ToList();
        AtomicFile.Replace(sessionsFile, stream =>
        {
            using var writer = new StreamWriter(stream, leaveOpen: true);
            foreach (var line in lines)
            {
                writer.WriteLine(line);
            }
        });
    }
}
