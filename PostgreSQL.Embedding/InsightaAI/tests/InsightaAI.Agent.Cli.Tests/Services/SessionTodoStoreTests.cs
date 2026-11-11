using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Storage;

namespace InsightaAI.Agent.Cli.Tests.Services;

public sealed class SessionTodoStoreTests
{
    [Fact]
    public async Task Save_Then_Load_RoundTrips()
    {
        var root = CreateTempDir();
        try
        {
            var store = new SessionTodoStore(root);
            var state = new TodoListState
            {
                Todos = new[]
                {
                    new TodoItem { Content = "Write design doc", Status = TodoStatus.Completed },
                    new TodoItem { Content = "Run tests", Status = TodoStatus.Pending }
                },
                ToolCallId = "call-42"
            };

            await store.SaveAsync("sess-1", state);
            var loaded = await store.LoadAsync("sess-1");

            Assert.NotNull(loaded);
            Assert.Equal(2, loaded!.Todos.Count);
            Assert.Equal("Write design doc", loaded.Todos[0].Content);
            Assert.Equal(TodoStatus.Completed, loaded.Todos[0].Status);
            Assert.Equal(TodoStatus.Pending, loaded.Todos[1].Status);
            Assert.Equal("call-42", loaded.ToolCallId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Load_WithMissingFile_ReturnsNull()
    {
        var root = CreateTempDir();
        try
        {
            var store = new SessionTodoStore(root);

            Assert.Null(await store.LoadAsync("never-written"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Load_WithCorruptedJson_ReturnsNullInsteadOfThrowing()
    {
        var root = CreateTempDir();
        var sessionDir = Path.Combine(root, "sess-corrupt");
        Directory.CreateDirectory(sessionDir);
        await File.WriteAllTextAsync(Path.Combine(sessionDir, "todos.json"), "{ not valid json !!");
        try
        {
            var store = new SessionTodoStore(root);

            // 损坏文件视作"从未写过"：宁可占位，不可错误清单（permissions.json 同一条安全直觉）
            Assert.Null(await store.LoadAsync("sess-corrupt"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Load_FiltersBlankContentItems()
    {
        var root = CreateTempDir();
        var sessionDir = Path.Combine(root, "sess-blank");
        Directory.CreateDirectory(sessionDir);
        await File.WriteAllTextAsync(
            Path.Combine(sessionDir, "todos.json"),
            """{ "version": 1, "todos": [ { "content": "valid", "status": "pending" }, { "content": "  ", "status": "pending" } ] }""");
        try
        {
            var store = new SessionTodoStore(root);
            var loaded = await store.LoadAsync("sess-blank");

            Assert.NotNull(loaded);
            var item = Assert.Single(loaded!.Todos);
            Assert.Equal("valid", item.Content);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Save_LeavesNoTempFileBehind()
    {
        var root = CreateTempDir();
        try
        {
            var store = new SessionTodoStore(root);
            await store.SaveAsync("sess-1", new TodoListState());

            Assert.True(File.Exists(Path.Combine(root, "sess-1", "todos.json")));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "sess-1"), "*.tmp"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "insighta-todo-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
