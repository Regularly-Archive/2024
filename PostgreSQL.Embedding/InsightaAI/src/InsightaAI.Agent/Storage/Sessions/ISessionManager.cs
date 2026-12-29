using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Storage.Sessions;

/// <summary>
/// 会话管理门面（session-storage-sqlite-design §3.1 v3）。
/// 组合 <see cref="ISessionStore"/>（索引）+ <see cref="IMessageStore"/>（正文）+
/// <see cref="ISessionDirectoryProvider"/>（目录），拥有跨库一致性不变量：
/// 消息追加/清空/替换自动同步索引计数，创建会话自动确保目录存在。
/// 调用方（Agent / ChatSession / 命令面）只依赖本接口，物理上无法绕过计数同步。
/// 范围纪律：仅收写侧生命周期与一致性 + 消息读取；纯索引查询（列表/查找）留在 ISessionStore。
/// </summary>
public interface ISessionManager
{
    /// <summary>创建会话（含目录 EnsureCreated）。新增子会话与主会话共用。</summary>
    Task<SessionRecord> CreateSessionAsync(string model, string provider, string? title = null, string? userId = null, string? workDir = null, string? parentSessionId = null, string? parentInvocationId = null, string? invocationId = null, string? projectId = null, ModelSelectionSet? modelOverrides = null);

    /// <summary>追加一条消息并同步索引计数（MessageCount += 1）。</summary>
    Task AddMessageAsync(string sessionId, MessageRecord message);

    /// <summary>
    /// Append a delivery record while holding the session write lock. Concurrent
    /// replacements are last-writer-wins. Implementers that support Inbox delivery must
    /// override this method. The default falls back to <see cref="AddMessageAsync"/>
    /// without an atomicity guarantee.
    /// </summary>
    Task AddMessageAtomicallyAsync(string sessionId, MessageRecord message) =>
        AddMessageAsync(sessionId, message);

    /// <summary>读取消息列表（limit 取最近 N 条）。</summary>
    Task<List<MessageRecord>> GetMessagesAsync(string sessionId, int? limit = null);

    /// <summary>清空消息并同步索引计数（MessageCount = 0）。</summary>
    Task ClearMessagesAsync(string sessionId);

    /// <summary>批量替换消息文件内容并一次性校正计数（MessageCount = records.Count）。</summary>
    Task ReplaceMessagesAsync(string sessionId, IReadOnlyList<MessageRecord> records);

    /// <summary>删除会话：先删目录（失败保留索引并抛出），成功后删索引行。</summary>
    Task DeleteSessionAsync(string sessionId);

    /// <summary>更新会话索引（model_overrides 等会话级字段）。</summary>
    Task UpdateSessionAsync(SessionRecord session);

    /// <summary>仅更新标题，避免覆盖并发更新的计数等字段。</summary>
    Task UpdateSessionTitleAsync(string sessionId, string title);

    // ---- 纯索引查询与目录派生（无状态副作用，透传底层 store；收进门面让调用方单依赖）----

    /// <summary>按 ID 查会话（含子会话）。</summary>
    Task<SessionRecord?> GetSessionAsync(string sessionId);

    /// <summary>按 ID 查主会话（非子会话）。</summary>
    Task<SessionRecord?> GetMainSessionAsync(string sessionId);

    /// <summary>分页列出会话索引（默认 limit 与 ISessionStore 一致）。</summary>
    Task<List<SessionRecord>> GetSessionsAsync(int offset = 0, int limit = 50);

    /// <summary>按归一化 workdir 查最近会话。</summary>
    Task<SessionRecord?> GetLastSessionForWorkDirAsync(string workDir);

    /// <summary>会话目录路径；无文件系统布局的实现返回 null（布局是存储私有细节）。</summary>
    string? GetSessionDirectory(string sessionId);
}
