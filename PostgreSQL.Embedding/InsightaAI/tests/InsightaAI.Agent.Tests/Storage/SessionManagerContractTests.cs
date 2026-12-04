using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;

namespace InsightaAI.Agent.Tests.Storage;

/// <summary>
/// ISessionManager 门面语义契约，索引族双实现参数化（P2 验收 spec）：
/// jsonl = JsonlSessionStore（现状），sqlite = SqliteSessionStore（insighta.db）。
/// 正文族两种组合都是 JsonlMessageStore（jsonl 直读协议冻结，P4 前生产形态即混合组合）。
/// JsonlMessageStore 序列化格式特有测试留在 JsonlMessageStorageTests。
/// </summary>
public sealed class SessionManagerContractTests : IDisposable
{
    private readonly string _tempDir;

    public SessionManagerContractTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"insighta-contract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); }
            catch { /* Test cleanup must not hide assertion failures. */ }
        }
    }

    public static TheoryData<string> StoreKinds => ["jsonl", "sqlite"];

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task AddMessageAsync_Should_IncrementMessageCount(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var session = await storage.CreateSessionAsync("model", "provider");

        await storage.AddMessageAsync(session.Id, new MessageRecord { Role = "user", Content = [new TextContent { Text = "one" }] });
        await storage.AddMessageAsync(session.Id, new MessageRecord { Role = "assistant", Content = [new TextContent { Text = "two" }] });

        var updated = await storage.GetSessionAsync(session.Id);
        Assert.NotNull(updated);
        Assert.Equal(2, updated!.MessageCount);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task ClearMessagesAsync_Should_ResetMessageCountToZero(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var session = await storage.CreateSessionAsync("model", "provider");
        await storage.AddMessageAsync(session.Id, new MessageRecord { Role = "user", Content = [new TextContent { Text = "one" }] });

        await storage.ClearMessagesAsync(session.Id);

        var updated = await storage.GetSessionAsync(session.Id);
        Assert.NotNull(updated);
        Assert.Equal(0, updated!.MessageCount);
        Assert.Empty(await storage.GetMessagesAsync(session.Id));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task ReplaceMessagesAsync_Should_WriteCountExactlyOnce(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var session = await storage.CreateSessionAsync("model", "provider");
        await storage.AddMessageAsync(session.Id, new MessageRecord { Role = "user", Content = [new TextContent { Text = "old" }] });

        var records = new List<MessageRecord>
        {
            new() { Role = "user", Content = [new TextContent { Text = "compacted-1" }] },
            new() { Role = "assistant", Content = [new TextContent { Text = "compacted-2" }] },
        };

        await storage.ReplaceMessagesAsync(session.Id, records);

        var updated = await storage.GetSessionAsync(session.Id);
        Assert.NotNull(updated);
        Assert.Equal(records.Count, updated!.MessageCount);
        Assert.Equal(2, (await storage.GetMessagesAsync(session.Id)).Count);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task GetSessionsAsync_Should_ApplyOffsetAndLimit(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var sessions = new List<SessionRecord>();
        for (var index = 0; index < 5; index++)
        {
            var session = await storage.CreateSessionAsync("model", "provider");
            session.UpdatedAt = DateTime.UtcNow.AddMinutes(index);
            await storage.UpdateSessionAsync(session);
            sessions.Add(session);
        }

        var page = await storage.GetSessionsAsync(offset: 1, limit: 2);

        Assert.Equal(2, page.Count);
        Assert.Equal(sessions[3].Id, page[0].Id);
        Assert.Equal(sessions[2].Id, page[1].Id);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task GetSessionsAsync_Should_ReturnEmpty_WhenOffsetExceedsCount(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        await storage.CreateSessionAsync("model", "provider");

        var page = await storage.GetSessionsAsync(offset: 5, limit: 10);

        Assert.Empty(page);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task CreateSessionAsync_ShouldPersistParentInvocationMetadata(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var session = await storage.CreateSessionAsync(
            "model", "provider", parentSessionId: "parent-session", parentInvocationId: "parent-invocation", invocationId: "child-invocation");

        var loaded = await storage.GetSessionAsync(session.Id);

        Assert.NotNull(loaded);
        Assert.Equal("parent-session", loaded!.ParentSessionId);
        Assert.Equal("parent-invocation", loaded.ParentInvocationId);
        Assert.Equal("child-invocation", loaded.InvocationId);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task CreateSessionAsync_ShouldPersistProjectId_AndSurviveUpdates(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var session = await storage.CreateSessionAsync("model", "provider", workDir: @"C:\demo", projectId: "abc123def456");
        Assert.Equal("abc123def456", session.ProjectId);

        var reloaded = await storage.GetSessionAsync(session.Id);
        Assert.NotNull(reloaded);
        Assert.Equal("abc123def456", reloaded!.ProjectId);

        // 消息追加触发 SessionRecord 更新后 ProjectId 不应丢失
        await storage.AddMessageAsync(session.Id, new MessageRecord
        {
            Role = "user",
            Content = [new TextContent { Text = "hi" }]
        });
        var afterMessage = await storage.GetSessionAsync(session.Id);
        Assert.NotNull(afterMessage);
        Assert.Equal("abc123def456", afterMessage!.ProjectId);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task UserVisibleSessionQueries_ShouldExcludeSubagentSessions(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var main = await storage.CreateSessionAsync("model", "provider", workDir: "project");
        main.UpdatedAt = DateTime.UtcNow.AddMinutes(-1);
        await storage.UpdateSessionAsync(main);

        var child = await storage.CreateSessionAsync(
            "model", "provider", workDir: "project", parentSessionId: main.Id);

        var sessions = await storage.GetSessionsAsync();
        var last = await storage.GetLastSessionForWorkDirAsync("project");

        Assert.Single(sessions);
        Assert.Equal(main.Id, sessions[0].Id);
        Assert.Equal(main.Id, last!.Id);
        Assert.Null(await storage.GetMainSessionAsync(child.Id));
        Assert.NotNull(await storage.GetSessionAsync(child.Id));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task DeleteSessionAsync_Should_RemoveSessionAndMessageDirectory(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var session = await storage.CreateSessionAsync("model", "provider");
        await storage.AddMessageAsync(session.Id, new MessageRecord
        {
            Role = "user",
            Content = [new TextContent { Text = "test" }]
        });

        await storage.DeleteSessionAsync(session.Id);

        Assert.Null(await storage.GetSessionAsync(session.Id));
        Assert.False(Directory.Exists(Path.Combine(_tempDir, session.Id)));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task DeleteSessionAsync_WhenDirectoryDeleteFails_Should_ThrowAndRetainIndex(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var session = await storage.CreateSessionAsync("model", "provider");
        await storage.AddMessageAsync(session.Id, new MessageRecord { Role = "user", Content = [new TextContent { Text = "keep" }] });

        // 占用会话目录内文件 → Directory.Delete 失败 → 门面必须向上抛，索引保留（M4 纪律）
        var blockerPath = Path.Combine(_tempDir, session.Id, "messages.jsonl");
        using (var blocker = new FileStream(blockerPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.DeleteSessionAsync(session.Id));
        }

        var retained = await storage.GetSessionAsync(session.Id);
        Assert.NotNull(retained);
        Assert.Equal(1, retained!.MessageCount);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task GetLastSessionForWorkDirAsync_ShouldIgnoreTrailingSeparator(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var workDir = Path.Combine(_tempDir, "proj");
        var session = await storage.CreateSessionAsync("model", "provider");
        session.WorkDir = workDir + Path.DirectorySeparatorChar;
        await storage.UpdateSessionAsync(session);

        var found = await storage.GetLastSessionForWorkDirAsync(workDir);

        Assert.NotNull(found);
        Assert.Equal(session.Id, found!.Id);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task GetLastSessionForWorkDirAsync_ShouldIgnoreCase_OnWindows(string kind)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var workDir = Path.Combine(_tempDir, "Proj");
        var session = await storage.CreateSessionAsync("model", "provider");
        session.WorkDir = workDir.ToLowerInvariant();
        await storage.UpdateSessionAsync(session);

        var found = await storage.GetLastSessionForWorkDirAsync(workDir);

        Assert.NotNull(found);
        Assert.Equal(session.Id, found!.Id);
    }

    /// <summary>
    /// 多实例并发冒烟（P2 验收项）：两个独立 store 实例（独立连接）并发写同一 insighta.db，
    /// 验证 WAL + Microsoft.Data.Sqlite 默认 BusyTimeout（30s）下无 SQLITE_BUSY 异常、写入零丢失。
    /// </summary>
    [Fact]
    public async Task SqliteConcurrentWriters_Should_NotLoseWrites()
    {
        var writerA = TestSessionStorage.CreateManager(_tempDir, "sqlite");
        var writerB = TestSessionStorage.CreateManager(_tempDir, "sqlite");

        var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            var manager = i % 2 == 0 ? writerA : writerB;
            var session = await manager.CreateSessionAsync("model", "provider");
            await manager.AddMessageAsync(session.Id, new MessageRecord { Role = "user", Content = [new TextContent { Text = $"m{i}" }] });
            return session.Id;
        }));

        var reader = TestSessionStorage.CreateManager(_tempDir, "sqlite");
        Assert.Equal(8, (await reader.GetSessionsAsync()).Count);
        foreach (var id in ids)
        {
            Assert.Equal(1, (await reader.GetSessionAsync(id))!.MessageCount);
        }
    }

    // --- pi M4 契约补齐：四个此前未进参数化 spec 的语义点 ---

    /// <summary>
    /// userId 过滤是 ISessionStore 层签名（ISessionManager 门面不透传），store 级直测。
    /// </summary>
    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task SessionStore_GetSessionsAsync_ShouldFilterByUserId(string kind)
    {
        var basePath = Path.Combine(_tempDir, kind + "-store");
        Directory.CreateDirectory(basePath);
        ISessionStore store = kind == "sqlite"
            ? new SqliteSessionStore(Path.Combine(basePath, "insighta.db"))
            : new JsonlSessionStore(basePath);

        await store.CreateSessionAsync("model", "provider", userId: "alice");
        await store.CreateSessionAsync("model", "provider", userId: "alice");
        await store.CreateSessionAsync("model", "provider", userId: "bob");

        var alice = await store.GetSessionsAsync(userId: "alice");
        var bob = await store.GetSessionsAsync(userId: "bob");

        Assert.Equal(2, alice.Count);
        Assert.All(alice, s => Assert.Equal("alice", s.UserId));
        Assert.Single(bob);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task BlankParentSessionId_ShouldNormalizeToNull_AndStayUserVisible(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        // m4 写侧 NULL 归一的核心场景：空串 parent 不得被误判为子会话
        var session = await storage.CreateSessionAsync("model", "provider", parentSessionId: "");

        var sessions = await storage.GetSessionsAsync();
        var main = await storage.GetMainSessionAsync(session.Id);

        Assert.Contains(sessions, s => s.Id == session.Id);
        Assert.NotNull(main);
        Assert.Equal(session.Id, main!.Id);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task ModelOverrides_ShouldRoundTripFaithfully(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var overrides = new ModelSelectionSet
        {
            Primary = new ModelSelection { Model = "glm-5.3", Thinking = ReasoningPreference.Deep },
            Vision = new ModelSelection { Model = "vision-x" }
        };

        var session = await storage.CreateSessionAsync("model", "provider", modelOverrides: overrides);
        var loaded = await storage.GetSessionAsync(session.Id);

        Assert.NotNull(loaded!.ModelOverrides);
        Assert.Equal("glm-5.3", loaded.ModelOverrides.Primary.Model);
        Assert.Equal(ReasoningPreference.Deep, loaded.ModelOverrides.Primary.Thinking);
        Assert.Equal("vision-x", loaded.ModelOverrides.Vision.Model);
        Assert.Null(loaded.ModelOverrides.Secondary.Model);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TitleUpdate_ShouldNotTouchMessageCount_AndUpdateKeepsCreatedAt(string kind)
    {
        var storage = TestSessionStorage.CreateManager(_tempDir, kind);
        var session = await storage.CreateSessionAsync("model", "provider", title: "initial");
        var createdAt = session.CreatedAt;
        await storage.AddMessageAsync(session.Id, new MessageRecord { Role = "user", Content = [new TextContent { Text = "a" }] });
        await storage.AddMessageAsync(session.Id, new MessageRecord { Role = "assistant", Content = [new TextContent { Text = "b" }] });

        // 标题级更新不动计数
        await storage.UpdateSessionTitleAsync(session.Id, "titled");
        var afterTitle = await storage.GetSessionAsync(session.Id);
        Assert.NotNull(afterTitle);
        Assert.Equal("titled", afterTitle!.Title);
        Assert.Equal(2, afterTitle.MessageCount);

        // 整条更新不覆盖 created_at（pi M1 spec：创建时间为不变属性）
        afterTitle.Title = "rewritten";
        await storage.UpdateSessionAsync(afterTitle);
        var afterUpdate = await storage.GetSessionAsync(session.Id);
        Assert.NotNull(afterUpdate);
        Assert.Equal("rewritten", afterUpdate!.Title);
        Assert.Equal(createdAt, afterUpdate.CreatedAt);
    }
}
