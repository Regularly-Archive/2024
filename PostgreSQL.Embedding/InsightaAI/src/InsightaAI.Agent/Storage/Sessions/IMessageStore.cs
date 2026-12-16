using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Storage.Sessions;

/// <summary>
/// 消息正文存储契约（session-storage-sqlite-design §3.1/§3.2）。
/// 只管 messages.jsonl 的追加/读取/清空；不回写会话索引（计数编排归调用方，
/// 经 <see cref="ISessionStore.RecordMessagesAppendedAsync"/> / <see cref="ISessionStore.RecordMessagesClearedAsync"/>）。
/// 落盘格式与 MessageConverters 冻结（desktop 直读协议）。
/// 并发假设：一会话一进程（run IPC 子进程独占会话、chat 单进程）。
/// </summary>
public interface IMessageStore
{
    /// <summary>追加一条消息。目录必须已存在（调用方经 <see cref="ISessionDirectoryProvider.EnsureCreatedAsync"/> 创建）。</summary>
    Task AddMessageAsync(string sessionId, MessageRecord message);

    /// <summary>
    /// Append a delivery record without exposing a partially written record. The caller must
    /// hold the session write lock. Concurrent replacements are last-writer-wins.
    /// Implementers that support Inbox delivery must override this method. The default
    /// falls back to <see cref="AddMessageAsync"/> without an atomicity guarantee.
    /// </summary>
    Task AddMessageAtomicallyAsync(string sessionId, MessageRecord message) =>
        AddMessageAsync(sessionId, message);

    /// <summary>获取消息列表（limit 取最近 N 条）。</summary>
    Task<List<MessageRecord>> GetMessagesAsync(string sessionId, int? limit = null);

    /// <summary>清空会话消息文件。</summary>
    Task ClearMessagesAsync(string sessionId);
}
