using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Sessions;

namespace InsightaAI.Agent.Cli.Tests;

public class ProjectStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _storePath;
    private readonly JsonProjectStore _store;

    public ProjectStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "insighta-proj-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_tempDir);
        _storePath = Path.Combine(_tempDir, "projects.json");
        _store = new JsonProjectStore(_storePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    private string NewProjectDir(string name)
    {
        var dir = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task UpsertAsync_ShouldRegisterNewProject_WithLeafName()
    {
        var dir = NewProjectDir("demo");

        var created = await _store.UpsertAsync(dir);

        Assert.Matches("^[0-9a-f]{12}$", created.Id);
        Assert.Equal("demo", created.Name);
        Assert.True(File.Exists(_storePath));
    }

    [Fact]
    public async Task UpsertAsync_ShouldReuseId_ForPathVariants()
    {
        var dir = NewProjectDir("demo");

        var first = await _store.UpsertAsync(dir);
        var variant = dir + Path.DirectorySeparatorChar;
        var second = await _store.UpsertAsync(variant);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.CreatedAt, second.CreatedAt);
        Assert.Single((await _store.ListAsync()), p => p.Id == first.Id);
    }

    [Fact]
    public async Task ListAsync_ShouldSortByUpdatedAtDescending()
    {
        var a = await _store.UpsertAsync(NewProjectDir("aaa"));
        var b = await _store.UpsertAsync(NewProjectDir("bbb"));
        await Task.Delay(20); // 系统时钟分辨率不足以区分相邻写入
        await _store.TouchAsync(a.Id);

        var list = await _store.ListAsync();

        // Touch 发生在 b 的 Upsert 之后：a 最近被引用，排在前
        Assert.Equal(a.Id, list[0].Id);
        Assert.Equal(b.Id, list[1].Id);
    }

    [Fact]
    public async Task ResolveAsync_ShouldPreferIdOverPath()
    {
        var dir = NewProjectDir("demo");
        var created = await _store.UpsertAsync(dir);

        var byId = await _store.ResolveAsync(created.Id);
        var byPath = await _store.ResolveAsync(dir);

        Assert.Equal(created.Id, byId!.Id);
        Assert.Equal(created.Id, byPath!.Id);
    }

    [Fact]
    public async Task ResolveAsync_ShouldReturnNull_WhenMissing()
    {
        Assert.Null(await _store.ResolveAsync("000000000000"));
        Assert.Null(await _store.ResolveAsync(Path.Combine(_tempDir, "ghost")));
    }

    [Fact]
    public async Task RenameAsync_ShouldUpdateName_AndClearOnBlank()
    {
        var dir = NewProjectDir("demo");
        var created = await _store.UpsertAsync(dir);

        var renamed = await _store.RenameAsync(created.Id, "  My Demo  ");
        var cleared = await _store.RenameAsync(created.Id, " ");

        Assert.Equal("My Demo", renamed!.Name);
        Assert.Null(cleared!.Name);
    }

    [Fact]
    public async Task MoveAsync_ShouldChangePath_KeepId()
    {
        var dir = NewProjectDir("demo");
        var created = await _store.UpsertAsync(dir);
        var newDir = NewProjectDir("moved");

        var moved = await _store.MoveAsync(created.Id, newDir);

        Assert.Equal(created.Id, moved!.Id);
        Assert.Equal(Path.GetFullPath(newDir), moved.Path);
        Assert.Equal(created.Id, (await _store.ResolveAsync(newDir))!.Id);
    }

    [Fact]
    public async Task MoveAsync_ShouldRejectOccupiedPath()
    {
        var dirA = NewProjectDir("aaa");
        var dirB = NewProjectDir("bbb");
        var a = await _store.UpsertAsync(dirA);
        var b = await _store.UpsertAsync(dirB);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.MoveAsync(a.Id, dirB));
        // 失败后注册表不变
        Assert.Equal(dirA, Path.GetFullPath((await _store.ResolveAsync(a.Id))!.Path));
        Assert.NotNull(await _store.ResolveAsync(b.Id));
    }

    [Fact]
    public async Task RemoveAsync_ShouldDeleteEntry()
    {
        var dir = NewProjectDir("demo");
        var created = await _store.UpsertAsync(dir);

        Assert.True(await _store.RemoveAsync(created.Id));
        Assert.Null(await _store.ResolveAsync(created.Id));
        Assert.False(await _store.RemoveAsync(created.Id));
    }

    [Fact]
    public async Task CorruptedFile_ShouldBeTreatedAsEmpty_AndRecoveredByNextWrite()
    {
        var dir = NewProjectDir("demo");
        await _store.UpsertAsync(dir);
        await File.WriteAllTextAsync(_storePath, "{ not json");

        Assert.Empty(await _store.ListAsync());

        var recreated = await _store.UpsertAsync(dir);
        Assert.Matches("^[0-9a-f]{12}$", recreated.Id);
        Assert.Single(await _store.ListAsync());
    }

    [Fact]
    public async Task MissingFile_ShouldStartEmpty()
    {
        Assert.Empty(await _store.ListAsync());
        Assert.Null(await _store.ResolveAsync("whatever"));
    }
}
