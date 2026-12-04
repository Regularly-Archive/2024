namespace InsightaAI.Agent.Storage.Sessions;

/// <summary>
/// 会话目录布局缺省实现：<c>{basePath}/{sessionId}/</c>。
/// 布局冻结（desktop 直读协议）：messages.jsonl、memories/、tool_results/、todos.json、permissions.json 等。
/// 目录生命周期（创建/删除）归本 provider（session-storage-sqlite-design §3.1）。
/// </summary>
public sealed class DefaultSessionDirectoryProvider : ISessionDirectoryProvider
{
    private readonly string _basePath;

    public DefaultSessionDirectoryProvider(string? basePath = null)
    {
        _basePath = basePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".insighta",
            "sessions");
    }

    /// <inheritdoc />
    public string? GetSessionDirectory(string sessionId) => GetSessionDir(sessionId);

    /// <inheritdoc />
    public Task EnsureCreatedAsync(string sessionId)
    {
        Directory.CreateDirectory(GetSessionDir(sessionId));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteAsync(string sessionId)
    {
        var sessionDir = GetSessionDir(sessionId);
        if (!Directory.Exists(sessionDir))
            return Task.CompletedTask;

        try
        {
            Directory.Delete(sessionDir, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删除失败（通常为文件占用）时保留索引条目并抛出：宁可留下可删除的活会话，
            // 也不留无索引的野目录。关闭占用方后重试即可。
            throw new InvalidOperationException(
                $"Failed to delete session directory '{sessionDir}'; session remains registered. " +
                "Close any process using the session and retry.", ex);
        }

        return Task.CompletedTask;
    }

    private string GetSessionDir(string sessionId) => Path.Combine(_basePath, sessionId);
}
