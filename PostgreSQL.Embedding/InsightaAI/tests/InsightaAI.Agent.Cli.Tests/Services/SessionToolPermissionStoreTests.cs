using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Sessions;

namespace InsightaAI.Agent.Cli.Tests.Services;

public sealed class SessionToolPermissionStoreTests
{
    [Fact]
    public async Task Persist_Then_Load_RoundTrips()
    {
        var root = CreateTempDir();
        try
        {
            var store = new SessionToolPermissionStore(root);

            await store.PersistAlwaysAllowedToolsAsync("s1", ["write_file", "bash", "bash", ""]);

            var loaded = await store.LoadAlwaysAllowedToolsAsync("s1");
            Assert.Equal(["bash", "write_file"], loaded); // 排序 + 去重
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Load_Missing_File_Returns_Empty()
    {
        var root = CreateTempDir();
        try
        {
            var store = new SessionToolPermissionStore(root);

            var loaded = await store.LoadAlwaysAllowedToolsAsync("no-such-session");

            Assert.Empty(loaded);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Load_Corrupted_Json_Returns_Empty()
    {
        var root = CreateTempDir();
        try
        {
            var sessionDir = Path.Combine(root, "s-bad");
            Directory.CreateDirectory(sessionDir);
            await File.WriteAllTextAsync(Path.Combine(sessionDir, "permissions.json"), "{ not json");

            var store = new SessionToolPermissionStore(root);
            var loaded = await store.LoadAlwaysAllowedToolsAsync("s-bad");

            Assert.Empty(loaded);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Persist_Overwrites_Previous_List()
    {
        var root = CreateTempDir();
        try
        {
            var store = new SessionToolPermissionStore(root);
            await store.PersistAlwaysAllowedToolsAsync("s2", ["bash"]);

            await store.PersistAlwaysAllowedToolsAsync("s2", ["bash", "web_fetch"]);

            var loaded = await store.LoadAlwaysAllowedToolsAsync("s2");
            Assert.Equal(["bash", "web_fetch"], loaded);
            Assert.False(File.Exists(Path.Combine(root, "s2", "permissions.json.tmp")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTempDir()
    {
        var root = Path.Combine(Path.GetTempPath(), $"perm-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
