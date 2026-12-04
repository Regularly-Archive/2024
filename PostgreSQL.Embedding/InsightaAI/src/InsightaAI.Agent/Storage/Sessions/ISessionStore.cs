using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Storage.Sessions;

/// <summary>
/// 会话索引存储契约（session-storage-sqlite-design §3.1）。
/// 只管 SessionRecord 索引；消息正文见 <see cref="IMessageStore"/>，
/// 目录布局见 <see cref="ISessionDirectoryProvider"/>。三者仅靠 sessionId 关联，互不依赖；
/// 跨库一致性（计数同步/目录生命周期）由 <see cref="ISessionManager"/> 编排。
/// </summary>
public interface ISessionStore
{
    /// <summary>创建会话。modelOverrides 为会话级模型选择记录（可空）。
    /// 不负责会话目录创建——调用方须经 <see cref="ISessionDirectoryProvider.EnsureCreatedAsync"/>。</summary>
    Task<SessionRecord> CreateSessionAsync(string model, string provider, string? title = null, string? userId = null, string? workDir = null, string? parentSessionId = null, string? parentInvocationId = null, string? invocationId = null, string? projectId = null, ModelSelectionSet? modelOverrides = null);

    /// <summary>获取会话。供运行时内部使用，可返回子会话。</summary>
    Task<SessionRecord?> GetSessionAsync(string sessionId);

    /// <summary>获取用户可见的主会话；子 Agent 会话不会返回。</summary>
    Task<SessionRecord?> GetMainSessionAsync(string sessionId);

    /// <summary>获取用户可见的主会话列表。</summary>
    Task<List<SessionRecord>> GetSessionsAsync(string? userId = null, int offset = 0, int limit = 50);

    /// <summary>获取指定工作目录下最近的用户可见主会话。</summary>
    Task<SessionRecord?> GetLastSessionForWorkDirAsync(string workDir);

    /// <summary>
    /// 更新会话（除 created_at 外全字段覆盖；创建时间为不变属性，两实现共同可观察行为，pi M1 spec 化）。
    /// 注意：这是整条索引替换语义，并发下会覆盖 Record* 增量——标题级更新请用 <see cref="UpdateSessionTitleAsync"/>。
    /// </summary>
    Task UpdateSessionAsync(SessionRecord session);

    /// <summary>仅更新会话标题，避免覆盖并发更新的消息计数等字段</summary>
    Task UpdateSessionTitleAsync(string sessionId, string title);

    /// <summary>删除会话索引行。目录删除由调用方编排（先目录后索引，见设计 §3.1-2）。</summary>
    Task DeleteSessionAsync(string sessionId);

    /// <summary>
    /// 记录消息追加对索引的影响（MessageCount += delta，UpdatedAt 刷新）。
    /// 编排点：Agent.cs 持久化回调 / compaction 重写、ChatSession.ReplaceMessagesAsync。
    /// 边界（设计 §3.1-1）：追加与计数不再原子，计数漂移可容忍。
    /// </summary>
    Task RecordMessagesAppendedAsync(string sessionId, int delta);

    /// <summary>记录消息清空对索引的影响（MessageCount = 0，UpdatedAt 刷新）。
    /// 编排点：Agent.cs compaction 重写、ChatSession.ClearAsync / ReplaceMessagesAsync。</summary>
    Task RecordMessagesClearedAsync(string sessionId);

    /// <summary>Batch count correction after message replacement (single index write): MessageCount = totalCount, UpdatedAt refresh.
    /// Orchestrated by SessionManager.ReplaceMessagesAsync (compaction batch semantics).</summary>
    Task RecordMessagesReplacedAsync(string sessionId, int totalCount);
}
