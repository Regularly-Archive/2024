using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Sessions;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Todos;

namespace InsightaAI.Agent.Tests.Storage;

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

    [Fact]
    public async Task Load_WithUtf8Bom_LoadsNormally()
    {
        var root = CreateTempDir();
        var sessionDir = Path.Combine(root, "sess-bom");
        Directory.CreateDirectory(sessionDir);
        var json = """{ "version": 1, "todos": [ { "content": "bom item", "status": "pending" } ] }""";
        // 写入带 UTF-8 BOM 的文件（编辑器/外部工具常见产物）
        File.WriteAllBytes(Path.Combine(sessionDir, "todos.json"), [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(json)]);
        try
        {
            var store = new SessionTodoStore(root);

            // BOM 不应让清单静默回落"从未写过"
            var loaded = await store.LoadAsync("sess-bom");
            Assert.NotNull(loaded);
            Assert.Single(loaded!.Todos);
            Assert.Equal("bom item", loaded.Todos[0].Content);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Load_WithMissingTodosProperty_ReturnsNull()
    {
        var root = CreateTempDir();
        var sessionDir = Path.Combine(root, "sess-missing");
        Directory.CreateDirectory(sessionDir);
        await File.WriteAllTextAsync(Path.Combine(sessionDir, "todos.json"), """{ "version": 1 }""");
        try
        {
            var store = new SessionTodoStore(root);

            // 缺 todos 属性 ≠ 显式清空：视作损坏回落"从未写过"（desktop 占位符态，不是空面板态）
            Assert.Null(await store.LoadAsync("sess-missing"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Load_WithExplicitEmptyTodos_ReturnsEmptyList()
    {
        var root = CreateTempDir();
        var sessionDir = Path.Combine(root, "sess-empty");
        Directory.CreateDirectory(sessionDir);
        await File.WriteAllTextAsync(Path.Combine(sessionDir, "todos.json"), """{ "version": 1, "todos": [] }""");
        try
        {
            var store = new SessionTodoStore(root);

            // 显式空数组 = 清空语义，与"从未写过"区分
            var loaded = await store.LoadAsync("sess-empty");
            Assert.NotNull(loaded);
            Assert.Empty(loaded!.Todos);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Save_WhenDestinationLocked_ThrowsCleanly_AfterRetryWait()
    {
        var root = CreateTempDir();
        try
        {
            var store = new SessionTodoStore(root);
            var destPath = Path.Combine(root, "sess-lock", "todos.json");
            await store.SaveAsync("sess-lock", new TodoListState());

            // 以 FileShare.Read 锁住目标：replace 需要删除权限，Move 必失败
            using var lockStream = new FileStream(destPath, FileMode.Open, FileAccess.Read, FileShare.Read);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var state = new TodoListState { Todos = [new TodoItem { Content = "x", Status = TodoStatus.Pending }] };
            // FileShare.Read 阻塞 replace：共享冲突抛 IOException，删除权限被拒抛 UnauthorizedAccessException
            await Assert.ThrowsAnyAsync<SystemException>(() => store.SaveAsync("sess-lock", state));
            sw.Stop();

            // FileIoRetry 5 次退避 25+50+100+200=375ms：耗时下界证明完整重试链发生过
            Assert.True(sw.ElapsedMilliseconds >= 300, $"elapsed={sw.ElapsedMilliseconds}ms, retries missing");
            // 目标保持原样（Move 失败不破坏旧文件），无临时文件残留
            Assert.True(File.Exists(destPath));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "sess-lock"), "*.tmp"));

            // 锁释放后正常写入
            lockStream.Dispose();
            await store.SaveAsync("sess-lock", state);
            var loaded = await store.LoadAsync("sess-lock");
            Assert.NotNull(loaded);
            Assert.Equal("x", loaded!.Todos.Single().Content);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "insighta-todo-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
