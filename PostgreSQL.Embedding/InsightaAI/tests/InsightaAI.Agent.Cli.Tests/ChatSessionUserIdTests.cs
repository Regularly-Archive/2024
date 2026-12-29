using InsightaAI.Agent.Cli.Apps.Chat;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Cli.Services.Sessions;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Tests.Shared;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// chat 会话创建落库 user_id 的行为锁定（fix/chat-session-userid）。
/// ChatApplication.GetOrCreateSessionAsync 新建分支直走 ISessionManager
/// （与 RunApplication.GetSessionAsync 同构），userId 随创建写入会话记录；
/// ChatSession.CreateAsync（无 userId 参数）已删除。缺此对齐时 chat 会话的
/// user_id 为 NULL，会被 SqliteSessionStore.GetSessionsAsync(userId) 的
/// 等值过滤排除在桌面端会话列表之外。
/// </summary>
public sealed class ChatSessionUserIdTests
{
    private static readonly InsightaAI.LLM.LlmClientFactory LlmClientFactory = new();

    private static ChatApplication CreateApp(ISessionManager sessionManager)
    {
        var config = new CliConfig { PrimaryModel = "test/model" };
        var factory = new AgentFactory(sessionManager, LoggerFactory.Create(_ => { }), LlmClientFactory);
        return new ChatApplication(
            sessionManager,
            new JsonProjectStore(Path.Combine(Path.GetTempPath(), "insighta-chat-userid-tests", Guid.NewGuid().ToString("N"), "projects.json")),
            factory,
            LlmClientFactory,
            config,
            CliBootstrap.Initialize(config));
    }

    private static ISessionManager NewSqliteStorage() =>
        TestSessionStorage.CreateManager(
            Path.Combine(Path.GetTempPath(), "insighta-chat-userid-tests", Guid.NewGuid().ToString("N")),
            kind: "sqlite");

    private static async Task<ChatSession?> InvokeGetOrCreateSessionAsync(
        ChatApplication app, CliConfig config, string userId)
    {
        // GetOrCreateSessionAsync 为 private：反射姿势同 ChatApprovalHookAttachmentTests.ToolHooks。
        // 走新建分支（sessionId=null, continueLast=false），resume 分支不经创建路径。
        var method = typeof(ChatApplication).GetMethod(
            "GetOrCreateSessionAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        var task = Assert.IsAssignableFrom<Task<ChatSession?>>(method.Invoke(app, new object?[] { null, false, config, "test", userId, new Func<string, bool>(_ => true) }));
        return await task;
    }

    [Fact]
    public async Task Create_PersistsUserIdIntoSessionRecord()
    {
        var storage = NewSqliteStorage();
        var app = CreateApp(storage);
        var config = new CliConfig { PrimaryModel = "test/model" };

        var session = await InvokeGetOrCreateSessionAsync(app, config, userId: "user_test1234abcd");

        Assert.NotNull(session);
        var persisted = await storage.GetMainSessionAsync(session!.SessionId);
        Assert.NotNull(persisted);
        Assert.Equal("user_test1234abcd", persisted!.UserId);
        Assert.Equal("model", persisted.Model); // 裸 modelId：与 run 的统一口径一致
        Assert.Equal("test", persisted.Provider);
    }

    [Fact]
    public async Task CreatedSession_MatchesRunStorageConvention_ProviderColumn()
    {
        // 与 run 创建路径（RunApplication.GetSessionAsync）同构的兜底断言：
        // 同一 manager 下两条通道产出的记录形态一致（裸 modelId + provider 分列 + user_id）。
        var storage = NewSqliteStorage();
        var app = CreateApp(storage);
        var config = new CliConfig { PrimaryModel = "test/model" };

        var chatSession = await InvokeGetOrCreateSessionAsync(app, config, userId: "user_aaa");
        var runRecord = await storage.CreateSessionAsync(
            "model", "test", userId: "user_aaa", workDir: Directory.GetCurrentDirectory());

        var chatRecord = await storage.GetMainSessionAsync(chatSession!.SessionId);
        Assert.NotNull(chatRecord);
        Assert.Equal(runRecord.Provider, chatRecord!.Provider);
        Assert.Equal(runRecord.UserId, chatRecord.UserId);
        Assert.False(string.IsNullOrEmpty(chatRecord.UserId));
    }
}
