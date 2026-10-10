using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Storage;

namespace InsightaAI.Agent.Cli.Tests;

public class SessionsCommandTests : IDisposable
{
    private readonly string _tempDir;
    private readonly JsonlMessageStorage _storage;
    private readonly JsonProjectStore _store;
    private readonly SessionsCommand _command;

    public SessionsCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "insighta-sess-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_tempDir);
        _storage = new JsonlMessageStorage(Path.Combine(_tempDir, "sessions"));
        _store = new JsonProjectStore(Path.Combine(_tempDir, "projects.json"));
        _command = new SessionsCommand(_storage, _store);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    private Task<SessionRecord> NewSessionAsync(string? title = null, string? projectId = null, string? workDir = null)
        => _storage.CreateSessionAsync("test-model", "test-provider", title, workDir: workDir, projectId: projectId);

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

    private string NewProjectDir(string name)
    {
        var dir = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(dir);
        return dir;
    }
}
