namespace InsightaAI.Agent.Storage.Sessions;

/// <summary>
/// 会话目录布局契约（session-storage-sqlite-design §3.1）。
/// 目录树（messages.jsonl、memories/、tool_results/、todos.json、permissions.json 等）
/// 是文件系统私有细节，与会话索引存储正交。布局冻结（desktop 直读协议）。
/// </summary>
public interface ISessionDirectoryProvider
{
    /// <summary>
    /// Returns the directory that holds all files of the given session, or null when the
    /// implementation has no file-system layout. Consumers (e.g. subagent adapters surfacing
    /// session references) use this instead of hardcoding the storage root, so the on-disk
    /// layout stays a private detail of the storage implementation.
    /// </summary>
    string? GetSessionDirectory(string sessionId) => null;

    /// <summary>
    /// 确保会话目录存在（含父目录）。会话创建后、首次消息写入前必须调用——
    /// <see cref="IMessageStore.AddMessageAsync"/> 是 FileMode.Append，目录缺失即 DirectoryNotFoundException。
    /// 通常经 SessionManager.CreateSessionAsync 自动调用，调用方无需手动触发。
    /// </summary>
    Task EnsureCreatedAsync(string sessionId);

    /// <summary>
    /// 删除会话目录（递归）。目录不存在时静默成功。
    /// 失败（文件占用等）时抛出——调用方（SessionManager.DeleteSessionAsync）保留索引行，
    /// 宁可留下可删除的活会话，不留无索引的野目录。
    /// </summary>
    Task DeleteAsync(string sessionId);
}
