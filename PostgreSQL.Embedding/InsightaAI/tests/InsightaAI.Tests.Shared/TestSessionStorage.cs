using InsightaAI.Agent.Storage;

namespace InsightaAI.Tests.Shared;

/// <summary>
/// 测试基建：构造指向临时目录的 jsonl 会话存储组合（SessionManager 门面）。
/// 三 store 共享同一 basePath，与生产 DI 装配（Program.cs）一致。
/// </summary>
public static class TestSessionStorage
{
    /// <summary>创建组合门面：JsonlSessionStore + JsonlMessageStore + DefaultSessionDirectoryProvider。</summary>
    public static ISessionManager CreateManager(string? basePath = null)
    {
        basePath ??= Path.Combine(Path.GetTempPath(), "insighta-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(basePath);
        return new SessionManager(
            new JsonlSessionStore(basePath),
            new JsonlMessageStore(basePath),
            new DefaultSessionDirectoryProvider(basePath));
    }
}
