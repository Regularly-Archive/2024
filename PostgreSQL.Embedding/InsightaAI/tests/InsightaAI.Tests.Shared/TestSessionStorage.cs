using InsightaAI.Agent.Storage.Sessions;

namespace InsightaAI.Tests.Shared;

/// <summary>
/// 测试基建：构造指向临时目录的会话存储组合（SessionManager 门面）。
/// 三 store 共享同一 basePath，与生产 DI 装配（Program.cs）一致。
/// </summary>
public static class TestSessionStorage
{
    /// <summary>
    /// 创建组合门面。kind = "jsonl"：JsonlSessionStore + JsonlMessageStore（现状全 jsonl）；
    /// kind = "sqlite"：SqliteSessionStore（insighta.db 索引族）+ JsonlMessageStore——
    /// 正文族 jsonl 直读协议冻结（desktop 依赖），P4 装配切换前生产形态即此混合组合。
    /// </summary>
    public static ISessionManager CreateManager(string? basePath = null, string kind = "jsonl")
    {
        basePath ??= Path.Combine(Path.GetTempPath(), "insighta-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(basePath);
        ISessionStore sessionStore = kind == "sqlite"
            ? new SqliteSessionStore(Path.Combine(basePath, "insighta.db"))
            : new JsonlSessionStore(basePath);
        return new SessionManager(
            sessionStore,
            new JsonlMessageStore(basePath),
            new DefaultSessionDirectoryProvider(basePath));
    }
}
