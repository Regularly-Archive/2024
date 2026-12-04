using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Projects;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// IProjectStore 语义测试，双实现参数化（P2：SqliteProjectStore 以 JsonProjectStore 为 spec）。
/// 损坏恢复（CorruptedFile）是 Json 实现特有行为，保留为独立 Fact。
/// </summary>
public class ProjectStoreTests : IDisposable
{
    private readonly string _tempDir;

    public ProjectStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "insighta-proj-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    /// <summary>双实现参数化（P2）。json → projects.json；sqlite → insighta.db。</summary>
    public static TheoryData<string> StoreKinds => ["json", "sqlite"];

    private IProjectStore CreateStore(string kind) =>
        kind == "sqlite"
            ? new SqliteProjectStore(Path.Combine(_tempDir, "insighta.db"))
            : new JsonProjectStore(Path.Combine(_tempDir, "projects.json"));

    private string NewProjectDir(string name)
    {
        var dir = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task UpsertAsync_ShouldRegisterNewProject_WithLeafName(string kind)
    {
        var store = CreateStore(kind);
        var dir = NewProjectDir("demo");

        var created = await store.UpsertAsync(dir);

        Assert.Matches("^[0-9a-f]{12}$", created.Id);
        Assert.Equal("demo", created.Name);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task UpsertAsync_ShouldReuseId_ForPathVariants(string kind)
    {
        var store = CreateStore(kind);
        var dir = NewProjectDir("demo");

        var first = await store.UpsertAsync(dir);
        var variant = dir + Path.DirectorySeparatorChar;
        var second = await store.UpsertAsync(variant);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.CreatedAt, second.CreatedAt);
        Assert.Single(await store.ListAsync(), p => p.Id == first.Id);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task ListAsync_ShouldSortByUpdatedAtDescending(string kind)
    {
        var store = CreateStore(kind);
        var a = await store.UpsertAsync(NewProjectDir("aaa"));
        var b = await store.UpsertAsync(NewProjectDir("bbb"));
        await Task.Delay(20); // 系统时钟分辨率不足以区分相邻写入
        await store.TouchAsync(a.Id);

        var list = await store.ListAsync();

        // Touch 发生在 b 的 Upsert 之后：a 最近被引用，排在前
        Assert.Equal(a.Id, list[0].Id);
        Assert.Equal(b.Id, list[1].Id);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task ResolveAsync_ShouldPreferIdOverPath(string kind)
    {
        var store = CreateStore(kind);
        var dir = NewProjectDir("demo");
        var created = await store.UpsertAsync(dir);

        var byId = await store.ResolveAsync(created.Id);
        var byPath = await store.ResolveAsync(dir);

        Assert.Equal(created.Id, byId!.Id);
        Assert.Equal(created.Id, byPath!.Id);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task ResolveAsync_ShouldReturnNull_WhenMissing(string kind)
    {
        var store = CreateStore(kind);

        Assert.Null(await store.ResolveAsync("000000000000"));
        Assert.Null(await store.ResolveAsync(Path.Combine(_tempDir, "ghost")));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task RenameAsync_ShouldUpdateName_AndClearOnBlank(string kind)
    {
        var store = CreateStore(kind);
        var dir = NewProjectDir("demo");
        var created = await store.UpsertAsync(dir);

        var renamed = await store.RenameAsync(created.Id, "  My Demo  ");
        var cleared = await store.RenameAsync(created.Id, " ");

        Assert.Equal("My Demo", renamed!.Name);
        Assert.Null(cleared!.Name);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task MoveAsync_ShouldChangePath_KeepId(string kind)
    {
        var store = CreateStore(kind);
        var dir = NewProjectDir("demo");
        var created = await store.UpsertAsync(dir);
        var newDir = NewProjectDir("moved");

        var moved = await store.MoveAsync(created.Id, newDir);

        Assert.Equal(created.Id, moved!.Id);
        Assert.Equal(Path.GetFullPath(newDir), moved.Path);
        Assert.Equal(created.Id, (await store.ResolveAsync(newDir))!.Id);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task MoveAsync_ShouldRejectOccupiedPath(string kind)
    {
        var store = CreateStore(kind);
        var dirA = NewProjectDir("aaa");
        var dirB = NewProjectDir("bbb");
        var a = await store.UpsertAsync(dirA);
        var b = await store.UpsertAsync(dirB);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MoveAsync(a.Id, dirB));
        // 失败后注册表不变
        Assert.Equal(dirA, Path.GetFullPath((await store.ResolveAsync(a.Id))!.Path));
        Assert.NotNull(await store.ResolveAsync(b.Id));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task RemoveAsync_ShouldDeleteEntry(string kind)
    {
        var store = CreateStore(kind);
        var dir = NewProjectDir("demo");
        var created = await store.UpsertAsync(dir);

        Assert.True(await store.RemoveAsync(created.Id));
        Assert.Null(await store.ResolveAsync(created.Id));
        Assert.False(await store.RemoveAsync(created.Id));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task MissingStore_ShouldStartEmpty(string kind)
    {
        var store = CreateStore(kind);

        Assert.Empty(await store.ListAsync());
        Assert.Null(await store.ResolveAsync("whatever"));
    }

    [Fact]
    public async Task CorruptedFile_ShouldBeTreatedAsEmpty_AndRecoveredByNextWrite()
    {
        var store = CreateStore("json");
        var dir = NewProjectDir("demo");
        await store.UpsertAsync(dir);
        var filePath = Path.Combine(_tempDir, "projects.json");
        await File.WriteAllTextAsync(filePath, "{ not json");

        Assert.Empty(await store.ListAsync());

        var recreated = await store.UpsertAsync(dir);
        Assert.Matches("^[0-9a-f]{12}$", recreated.Id);
        Assert.Single(await store.ListAsync());
    }
}
