using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.Agent.Cli.Services.Sessions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;

namespace InsightaAI.Agent.Cli.Tests;

[Collection("Console output")]
public class SessionsCommandTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ISessionManager _storage;
    private readonly JsonProjectStore _store;
    private readonly SessionsCommand _command;

    public SessionsCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "insighta-sess-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_tempDir);
        _storage = TestSessionStorage.CreateManager(Path.Combine(_tempDir, "sessions"));
        _store = new JsonProjectStore(Path.Combine(_tempDir, "projects.json"));
        _command = new SessionsCommand(_storage, _store);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    private Task<SessionRecord> NewSessionAsync(string? title = null, string? projectId = null, string? workDir = null)
        => _storage.CreateSessionAsync("test-model", "test-provider", title, workDir: workDir, projectId: projectId);

    // ---------- list --json 投影：overrides 优先（设计 §7） ----------

    [Fact]
    public async Task JsonProjection_ShouldPrefer_ModelOverridesPrimary()
    {
        var session = await NewSessionAsync();
        var reloaded = await _storage.GetMainSessionAsync(session.Id);
        reloaded!.ModelOverrides = new InsightaAI.Agent.Models.ModelSelectionSet { Primary = { Model = "zai/new-model" } };
        await _storage.UpdateSessionAsync(reloaded);

        var item = SessionJsonItem.FromRecord(reloaded);

        Assert.Equal("zai/new-model", item.Model);
        Assert.Equal("zai", item.Provider);
    }

    [Fact]
    public async Task JsonProjection_ShouldExpose_ThinkingLevel()
    {
        var session = await NewSessionAsync();
        var reloaded = await _storage.GetMainSessionAsync(session.Id);
        reloaded!.ModelOverrides = new InsightaAI.Agent.Models.ModelSelectionSet
        {
            Primary = { Model = "zai/new-model", Thinking = ReasoningPreference.Balance }
        };
        await _storage.UpdateSessionAsync(reloaded);

        var item = SessionJsonItem.FromRecord(reloaded);

        Assert.Equal("balance", item.ThinkingLevel);
    }

    [Fact]
    public async Task JsonProjection_ShouldFallback_ToSnapshotFields_WhenNoOverrides()
    {
        var record = await _storage.CreateSessionAsync("bare-model", "bare-provider");

        var item = SessionJsonItem.FromRecord(record);

        Assert.Equal("bare-model", item.Model);
        Assert.Equal("bare-provider", item.Provider);
        Assert.Null(item.ThinkingLevel);
    }

    // ---------- UpdateModelOverridesAsync：兼容字段同步（设计 §7） ----------

    [Fact]
    public async Task UpdateModelOverrides_ShouldSync_CompatModelProviderFields()
    {
        var record = await _storage.CreateSessionAsync("old-model", "old-provider");
        var chatSession = new ChatSession(_storage, record);

        await chatSession.UpdateModelOverridesAsync(
            new InsightaAI.Agent.Models.ModelSelectionSet { Primary = { Model = "zai/new-model" } });

        var reloaded = await _storage.GetMainSessionAsync(record.Id);
        Assert.Equal("zai/new-model", reloaded!.ModelOverrides!.Primary.Model);
        Assert.Equal("zai", reloaded.Provider);
        Assert.Equal("new-model", reloaded.Model);
    }

    // ---------- rename ----------

    [Fact]
    public async Task RenameAsync_ShouldOverwriteTitle()
    {
        var session = await NewSessionAsync("old title");

        var exitCode = await _command.RenameAsync(session.Id, "new title");

        Assert.Equal(0, exitCode);
        var reloaded = await _storage.GetMainSessionAsync(session.Id);
        Assert.Equal("new title", reloaded!.Title);
    }

    [Fact]
    public async Task RenameAsync_ShouldOverwriteEvenWhenTitleExists()
    {
        var session = await NewSessionAsync("old title");

        await _command.RenameAsync(session.Id, "first rename");
        var exitCode = await _command.RenameAsync(session.Id, "second rename");

        Assert.Equal(0, exitCode);
        var reloaded = await _storage.GetMainSessionAsync(session.Id);
        Assert.Equal("second rename", reloaded!.Title);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RenameAsync_ShouldReject_EmptyTitle(string? title)
    {
        var session = await NewSessionAsync("old title");

        var exitCode = await _command.RenameAsync(session.Id, title);

        Assert.Equal(1, exitCode);
        var reloaded = await _storage.GetMainSessionAsync(session.Id);
        Assert.Equal("old title", reloaded!.Title);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RenameAsync_ShouldReject_EmptySessionId(string? sessionId)
    {
        Assert.Equal(1, await _command.RenameAsync(sessionId, "title"));
    }

    [Fact]
    public async Task RenameAsync_ShouldFail_WhenSessionMissing()
    {
        Assert.Equal(1, await _command.RenameAsync("no-such-session", "title"));
    }

    // ---------- delete 目标校验 ----------

    [Fact]
    public async Task DeleteAsync_ShouldReject_WhenBothTargets()
    {
        var session = await NewSessionAsync();
        var project = await _store.UpsertAsync(NewProjectDir("demo"));

        var exitCode = await _command.DeleteAsync(session.Id, project.Id);

        Assert.Equal(1, exitCode);
        Assert.NotNull(await _storage.GetMainSessionAsync(session.Id));
        Assert.NotNull(await _store.ResolveAsync(project.Id));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData(null, "")]
    public async Task DeleteAsync_ShouldReject_WhenNoTarget(string? sessionId, string? project)
    {
        Assert.Equal(1, await _command.DeleteAsync(sessionId, project));
    }

    [Fact]
    public async Task DeleteAsync_BySessionId_ShouldDeleteSingle()
    {
        var kept = await NewSessionAsync();
        var session = await NewSessionAsync();

        var exitCode = await _command.DeleteAsync(session.Id, null);

        Assert.Equal(0, exitCode);
        Assert.Null(await _storage.GetMainSessionAsync(session.Id));
        Assert.NotNull(await _storage.GetMainSessionAsync(kept.Id));
    }

    // ---------- delete 按项目批量 ----------

    [Fact]
    public async Task DeleteAsync_ByProject_ShouldDeleteSessionsAndUnregisterProject()
    {
        var projectDir = NewProjectDir("demo");
        var project = await _store.UpsertAsync(projectDir);
        var first = await NewSessionAsync(projectId: project.Id, workDir: projectDir);
        var second = await NewSessionAsync(projectId: project.Id, workDir: projectDir);
        var other = await NewSessionAsync();

        var exitCode = await _command.DeleteAsync(null, project.Id);

        Assert.Equal(0, exitCode);
        Assert.Null(await _storage.GetMainSessionAsync(first.Id));
        Assert.Null(await _storage.GetMainSessionAsync(second.Id));
        Assert.NotNull(await _storage.GetMainSessionAsync(other.Id));
        Assert.Null(await _store.ResolveAsync(project.Id));
    }

    [Fact]
    public async Task DeleteAsync_ShouldFailGracefully_WhenSessionFileLocked()
    {
        var session = await NewSessionAsync();
        var sessionDir = Path.Combine(_tempDir, "sessions", session.Id);
        var lockPath = Path.Combine(sessionDir, "locked.bin");
        await File.WriteAllTextAsync(lockPath, "locked");
        using var stream = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None);

        var exitCode = await _command.DeleteAsync(session.Id);

        // 锁定文件不崩溃：友好报错，会话保持注册（存储层语义：宁可留下可删除的活会话）
        Assert.Equal(1, exitCode);
        Assert.NotNull(await _storage.GetMainSessionAsync(session.Id));
    }

    [Fact]
    public async Task DeleteAsync_ByProject_ShouldReportPartialFailure_WhenSessionLocked()
    {
        var projectDir = NewProjectDir("demo");
        var project = await _store.UpsertAsync(projectDir);
        var locked = await NewSessionAsync(projectId: project.Id, workDir: projectDir);
        var free = await NewSessionAsync(projectId: project.Id, workDir: projectDir);
        var lockPath = Path.Combine(_tempDir, "sessions", locked.Id, "locked.bin");
        await File.WriteAllTextAsync(lockPath, "locked");
        using var stream = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None);

        var exitCode = await _command.DeleteAsync(null, project.Id);

        // 批删部分失败：成功的照删，锁定的留下，项目注册不解除（避免孤儿会话）
        Assert.Equal(1, exitCode);
        Assert.NotNull(await _storage.GetMainSessionAsync(locked.Id));
        Assert.Null(await _storage.GetMainSessionAsync(free.Id));
        Assert.NotNull(await _store.ResolveAsync(project.Id));
    }

    [Fact]
    public async Task DeleteAsync_ByProject_ShouldMatchLegacySessionsByWorkDir()
    {
        var projectDir = NewProjectDir("legacy");
        var project = await _store.UpsertAsync(projectDir);
        // 历史会话：ProjectId 未记录，仅 WorkDir 匹配
        var legacy = await NewSessionAsync(workDir: projectDir);

        var exitCode = await _command.DeleteAsync(null, project.Id);

        Assert.Equal(0, exitCode);
        Assert.Null(await _storage.GetMainSessionAsync(legacy.Id));
    }

    [Fact]
    public async Task DeleteAsync_ByProject_ShouldFail_WhenProjectMissing()
    {
        Assert.Equal(1, await _command.DeleteAsync(null, "no-such-project"));
    }

    [Fact]
    public async Task DeleteAsync_ByProject_ShouldKeepOtherProjectsSessions()
    {
        var projectDir = NewProjectDir("demo");
        var project = await _store.UpsertAsync(projectDir);
        var otherDir = NewProjectDir("other");
        var otherProject = await _store.UpsertAsync(otherDir);
        var mine = await NewSessionAsync(projectId: project.Id, workDir: projectDir);
        var theirs = await NewSessionAsync(projectId: otherProject.Id, workDir: otherDir);

        var exitCode = await _command.DeleteAsync(null, project.Id);

        Assert.Equal(0, exitCode);
        Assert.Null(await _storage.GetMainSessionAsync(mine.Id));
        Assert.NotNull(await _storage.GetMainSessionAsync(theirs.Id));
        Assert.NotNull(await _store.ResolveAsync(otherProject.Id));
    }

    // ---------- delete 未注册路径兜底 ----------

    [Fact]
    public async Task DeleteAsync_ByProject_UnregisteredPath_ShouldFallbackToWorkDir()
    {
        var workDir = NewProjectDir("tmp-work");
        var otherDir = NewProjectDir("elsewhere");
        var unregisteredA = await NewSessionAsync(workDir: workDir);
        // 路径兜底不限 ProjectId：宿主按 cwd 分组，ProjectId 可能指向别处
        var unregisteredB = await NewSessionAsync(projectId: "proj-x", workDir: workDir);
        var kept = await NewSessionAsync(workDir: otherDir);
        var registered = await _store.UpsertAsync(NewProjectDir("keep"));

        var exitCode = await _command.DeleteAsync(null, workDir);

        Assert.Equal(0, exitCode);
        Assert.Null(await _storage.GetMainSessionAsync(unregisteredA.Id));
        Assert.Null(await _storage.GetMainSessionAsync(unregisteredB.Id));
        Assert.NotNull(await _storage.GetMainSessionAsync(kept.Id));
        // 未注册路径只清会话，不写注册表
        Assert.Null(await _store.ResolveAsync(workDir));
        Assert.NotNull(await _store.ResolveAsync(registered.Id));
    }

    [Fact]
    public async Task DeleteAsync_ByProject_UnregisteredPath_ShouldFail_WhenNoSessionsMatch()
    {
        var kept = await NewSessionAsync(workDir: NewProjectDir("elsewhere"));
        var emptyDir = NewProjectDir("empty-work");

        var exitCode = await _command.DeleteAsync(null, emptyDir);

        Assert.Equal(1, exitCode);
        Assert.NotNull(await _storage.GetMainSessionAsync(kept.Id));
    }

    // ---------- list 未注册路径兜底 ----------

    [Fact]
    public async Task ListAsync_ByProject_UnregisteredPath_ShouldFilterByWorkDir()
    {
        var workDir = NewProjectDir("tmp-work");
        var mine = await NewSessionAsync(workDir: workDir);
        var other = await NewSessionAsync(workDir: NewProjectDir("elsewhere"));

        var original = Console.Out;
        var buffer = new StringWriter();
        Console.SetOut(buffer);
        int exitCode;
        try
        {
            exitCode = await _command.ListAsync(workDir, json: true);
        }
        finally
        {
            Console.SetOut(original);
        }

        Assert.Equal(0, exitCode);
        var items = System.Text.Json.JsonSerializer.Deserialize<List<SessionJsonItem>>(
            buffer.ToString(),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(items);
        Assert.Contains(items!, s => s.Id == mine.Id);
        Assert.DoesNotContain(items!, s => s.Id == other.Id);
    }

    // ---------- update ----------

    [Fact]
    public async Task UpdateAsync_ShouldReject_ExclusiveModelAndClear()
    {
        var session = await NewSessionAsync();
        var exitCode = await _command.UpdateAsync(session.Id, "p/m", null, null, null, clearModel: true, false, false);
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task UpdateAsync_ShouldReject_NoChanges()
    {
        var session = await NewSessionAsync();
        var exitCode = await _command.UpdateAsync(session.Id, null, null, null, null, false, false, false);
        Assert.Equal(1, exitCode);
    }

    [Theory]
    [InlineData("turbo")]
    [InlineData("medium")]
    public async Task UpdateAsync_ShouldReject_InvalidThinking(string thinking)
    {
        var session = await NewSessionAsync();
        var exitCode = await _command.UpdateAsync(session.Id, null, null, null, thinking, false, false, false);
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task UpdateAsync_ShouldReject_EmptySessionId()
    {
        var exitCode = await _command.UpdateAsync(" ", null, null, null, "fast", false, false, false);
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task UpdateAsync_ShouldFail_WhenSessionMissing()
    {
        var exitCode = await _command.UpdateAsync("no-such-session", null, null, null, "fast", false, false, false);
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task UpdateAsync_ThinkingOnly_FixesLegacyPrimaryBaseline()
    {
        // 旧记录（无 model_overrides）先按 provider/Model 固化 primary 基准，再写 thinking（§6.5）
        var session = await NewSessionAsync();
        Assert.Null(session.ModelOverrides);

        var exitCode = await _command.UpdateAsync(session.Id, null, null, null, "fast", false, false, false);
        Assert.Equal(0, exitCode);

        var reloaded = await ChatSession.LoadAsync(_storage, session.Id);
        Assert.NotNull(reloaded!.ModelOverrides);
        Assert.Equal("test-provider/test-model", reloaded.ModelOverrides!.Primary.Model);
        Assert.Equal(ReasoningPreference.Fast, reloaded.ModelOverrides!.Primary.Thinking);
    }

    [Fact]
    public async Task UpdateAsync_ThinkingOnly_LegacyFullRefModel_IsNotDoublePrefixed()
    {
        // pi 二轮 M1：统一前 chat 会话的 model 列存完整引用（含 '/'）。thinking-only 更新固化
        // primary 基准时不得产出 provider/provider/model 双前缀并持久化（resume 双通道必挂）。
        var session = await NewSessionAsync();
        var record = await _storage.GetMainSessionAsync(session.Id);
        record!.Model = "test-provider/test-model"; // legacy 行：统一前 chat 创建点写入完整引用
        await _storage.UpdateSessionAsync(record);

        var exitCode = await _command.UpdateAsync(session.Id, null, null, null, "fast", false, false, false);
        Assert.Equal(0, exitCode);

        var reloaded = await ChatSession.LoadAsync(_storage, session.Id);
        Assert.NotNull(reloaded!.ModelOverrides);
        Assert.Equal("test-provider/test-model", reloaded.ModelOverrides!.Primary.Model); // 原样，非双前缀
        Assert.Equal(ReasoningPreference.Fast, reloaded.ModelOverrides!.Primary.Thinking);
    }

    [Fact]
    public async Task UpdateAsync_ClearSlots_LeavesOverridesNull()
    {
        // --clear-* = 回退跟随全局：清后槽位为 null（即使固化基准也被清除）
        var session = await NewSessionAsync();

        var exitCode = await _command.UpdateAsync(
            session.Id, null, null, null, null,
            clearModel: true, clearSecondaryModel: true, clearVisionModel: true);
        Assert.Equal(0, exitCode);

        var reloaded = await ChatSession.LoadAsync(_storage, session.Id);
        Assert.NotNull(reloaded!.ModelOverrides);
        Assert.Null(reloaded.ModelOverrides!.Primary.Model);
        Assert.Null(reloaded.ModelOverrides!.Secondary.Model);
        Assert.Null(reloaded.ModelOverrides!.Vision.Model);
    }

    [Fact]
    public async Task UpdateAsync_SingleSlotClear_KeepsOthers()
    {
        var session = await NewSessionAsync();

        // 只清 vision，primary 固化基准保留
        var exitCode = await _command.UpdateAsync(
            session.Id, null, null, null, null,
            clearModel: false, clearSecondaryModel: false, clearVisionModel: true);
        Assert.Equal(0, exitCode);

        var reloaded = await ChatSession.LoadAsync(_storage, session.Id);
        Assert.Equal("test-provider/test-model", reloaded!.ModelOverrides!.Primary.Model);
        Assert.Null(reloaded.ModelOverrides!.Vision.Model);
    }

    // ---------- update --thinking 写入校验（P3）：配置齐全才判定，缺配置放行 ----------

    [Fact]
    public void SupportsThinking_RejectsUnsupportedLevel()
    {
        // gemini-2.5-flash 目录条目只支持 default/off：balance 被拒（验收 P3 场景）
        var (config, auth) = NewThinkingFixture("gemini", "gemini-2.5-flash", "gemini");

        Assert.False(SessionsCommand.SupportsThinking(
            config, auth, "gemini/gemini-2.5-flash", ReasoningPreference.Balance,
            InsightaAI.Agent.Cli.Models.ModelReasoningCapabilityCatalog.LoadDefault()));
    }

    [Fact]
    public void SupportsThinking_AcceptsSupportedLevel()
    {
        var (config, auth) = NewThinkingFixture("gemini", "gemini-2.5-flash", "gemini");

        Assert.True(SessionsCommand.SupportsThinking(
            config, auth, "gemini/gemini-2.5-flash", ReasoningPreference.Off,
            InsightaAI.Agent.Cli.Models.ModelReasoningCapabilityCatalog.LoadDefault()));
    }

    [Fact]
    public void SupportsThinking_PassesThrough_UnknownModel()
    {
        // 模型不在 models.json：放行（运行时 ModelReasoningMiddleware 兜底拒绝）
        var config = new InsightaAI.Agent.Cli.Models.CliConfig();
        var auth = new InsightaAI.Agent.Cli.Models.AuthConfig();

        Assert.True(SessionsCommand.SupportsThinking(
            config, auth, "ghost/unknown", ReasoningPreference.Balance,
            InsightaAI.Agent.Cli.Models.ModelReasoningCapabilityCatalog.LoadDefault()));
    }

    [Fact]
    public void SupportsThinking_PassesThrough_UnknownProvider()
    {
        var (config, auth) = NewThinkingFixture("other-adapter", "m", "openai");

        Assert.True(SessionsCommand.SupportsThinking(
            config, auth, "zhipu/m", ReasoningPreference.Balance,
            InsightaAI.Agent.Cli.Models.ModelReasoningCapabilityCatalog.LoadDefault()));
    }

    [Fact]
    public void SupportsThinking_Glm53_RejectsOff()
    {
        // GLM-5.3 系思考恒开（目录无 off 档）：off 被拒——真发 disabled 会 400 code 1210
        var (config, auth) = NewThinkingFixture("zhipu", "glm-5.3-flash", "anthropic");

        Assert.False(SessionsCommand.SupportsThinking(
            config, auth, "zhipu/glm-5.3-flash", ReasoningPreference.Off,
            InsightaAI.Agent.Cli.Models.ModelReasoningCapabilityCatalog.LoadDefault()));
    }

    [Fact]
    public void SupportsThinking_Glm53_AcceptsEffortLevels()
    {
        var (config, auth) = NewThinkingFixture("zhipu", "glm-5.3-flash", "anthropic");

        Assert.True(SessionsCommand.SupportsThinking(
            config, auth, "zhipu/glm-5.3-flash", ReasoningPreference.Balance,
            InsightaAI.Agent.Cli.Models.ModelReasoningCapabilityCatalog.LoadDefault()));
        Assert.True(SessionsCommand.SupportsThinking(
            config, auth, "zhipu/glm-5.3-flash", ReasoningPreference.Deep,
            InsightaAI.Agent.Cli.Models.ModelReasoningCapabilityCatalog.LoadDefault()));
    }

    private static (InsightaAI.Agent.Cli.Models.CliConfig Config, InsightaAI.Agent.Cli.Models.AuthConfig Auth) NewThinkingFixture(
        string provider, string modelId, string adapter)
    {
        var config = new InsightaAI.Agent.Cli.Models.CliConfig();
        config.Models[$"{provider}/{modelId}"] = new InsightaAI.Agent.Cli.Models.ModelEntry { ModelId = modelId };
        var auth = new InsightaAI.Agent.Cli.Models.AuthConfig();
        auth.Providers[provider] = new InsightaAI.Agent.Cli.Models.ProviderEntry { Adapter = adapter };
        return (config, auth);
    }

    private string NewProjectDir(string name)
    {
        var dir = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(dir);
        return dir;
    }
}
