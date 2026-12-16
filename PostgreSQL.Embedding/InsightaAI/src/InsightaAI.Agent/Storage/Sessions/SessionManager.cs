using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Storage.Sessions;

/// <summary>
/// <see cref="ISessionManager"/> 缺省实现：组合三 store，拥有计数同步不变量。
/// 目录 provider 可空（纯内存/测试场景），为 null 时跳过目录编排。
/// </summary>
public class SessionManager : ISessionManager
{
    private readonly ISessionStore _sessionStore;
    private readonly IMessageStore _messageStore;
    private readonly ISessionDirectoryProvider? _directoryProvider;

    public SessionManager(ISessionStore sessionStore, IMessageStore messageStore, ISessionDirectoryProvider? directoryProvider = null)
    {
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _messageStore = messageStore ?? throw new ArgumentNullException(nameof(messageStore));
        _directoryProvider = directoryProvider;
    }

    /// <inheritdoc />
    public async Task<SessionRecord> CreateSessionAsync(string model, string provider, string? title = null, string? userId = null, string? workDir = null, string? parentSessionId = null, string? parentInvocationId = null, string? invocationId = null, string? projectId = null, ModelSelectionSet? modelOverrides = null)
    {
        var session = await _sessionStore.CreateSessionAsync(model, provider, title, userId, workDir, parentSessionId, parentInvocationId, invocationId, projectId, modelOverrides);
        if (_directoryProvider != null)
        {
            await _directoryProvider.EnsureCreatedAsync(session.Id);
        }
        return session;
    }

    /// <inheritdoc />
    public async Task AddMessageAsync(string sessionId, MessageRecord message)
    {
        await _messageStore.AddMessageAsync(sessionId, message);
        await _sessionStore.RecordMessagesAppendedAsync(sessionId, 1);
    }

    public async Task AddMessageAtomicallyAsync(string sessionId, MessageRecord message)
    {
        await _messageStore.AddMessageAtomicallyAsync(sessionId, message);
        await _sessionStore.RecordMessagesAppendedAsync(sessionId, 1);
    }

    /// <inheritdoc />
    public Task<List<MessageRecord>> GetMessagesAsync(string sessionId, int? limit = null)
        => _messageStore.GetMessagesAsync(sessionId, limit);

    /// <inheritdoc />
    public async Task ClearMessagesAsync(string sessionId)
    {
        await _messageStore.ClearMessagesAsync(sessionId);
        await _sessionStore.RecordMessagesClearedAsync(sessionId);
    }

    /// <inheritdoc />
    public async Task ReplaceMessagesAsync(string sessionId, IReadOnlyList<MessageRecord> records)
    {
        await _messageStore.ClearMessagesAsync(sessionId);
        foreach (var record in records)
        {
            await _messageStore.AddMessageAsync(sessionId, record);
        }
        await _sessionStore.RecordMessagesReplacedAsync(sessionId, records.Count);
    }

    /// <inheritdoc />
    public async Task DeleteSessionAsync(string sessionId)
    {
        // 先删目录：失败时抛出并保留索引（宁可留下可删除的活会话，不留无索引的野目录）
        if (_directoryProvider != null)
        {
            await _directoryProvider.DeleteAsync(sessionId);
        }
        await _sessionStore.DeleteSessionAsync(sessionId);
    }

    /// <inheritdoc />
    public Task UpdateSessionAsync(SessionRecord session)
        => _sessionStore.UpdateSessionAsync(session);

    /// <inheritdoc />
    public Task UpdateSessionTitleAsync(string sessionId, string title)
        => _sessionStore.UpdateSessionTitleAsync(sessionId, title);

    /// <inheritdoc />
    public Task<SessionRecord?> GetSessionAsync(string sessionId)
        => _sessionStore.GetSessionAsync(sessionId);

    /// <inheritdoc />
    public Task<SessionRecord?> GetMainSessionAsync(string sessionId)
        => _sessionStore.GetMainSessionAsync(sessionId);

    /// <inheritdoc />
    public Task<List<SessionRecord>> GetSessionsAsync(int offset = 0, int limit = 50)
        => _sessionStore.GetSessionsAsync(userId: null, offset, limit);

    /// <inheritdoc />
    public Task<SessionRecord?> GetLastSessionForWorkDirAsync(string workDir)
        => _sessionStore.GetLastSessionForWorkDirAsync(workDir);

    /// <inheritdoc />
    public string? GetSessionDirectory(string sessionId)
        => _directoryProvider?.GetSessionDirectory(sessionId);
}
