using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Todos;
using InsightaAI.Agent.Tools.BuiltIn;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace InsightaAI.Agent.Tests.Tools;

public sealed class TodoToolTests
{
    [Fact]
    public async Task ExecuteAsync_WithValidTodos_PersistsStateAndReturnsCounts()
    {
        var store = new InMemoryTodoStore();
        var emitter = new RecordingEventEmitter();
        var tool = new TodoTool();

        var result = await tool.ExecuteAsync(
            BuildArgs(("Write design doc", "in_progress"), ("Run tests", "pending"), ("Ship release", "pending")),
            CreateContext(store, emitter));

        Assert.False(result.IsError);
        var saved = store.Saved!.Value;
        Assert.Equal(3, saved.State.Todos.Count);
        Assert.Equal("sess-1", saved.SessionIdKey);
        Assert.Equal("call-1", saved.State.ToolCallId);
        Assert.Contains("2 pending, 1 in progress, 0 completed", Text(result));
        Assert.Contains("(3 total)", Text(result));

        // 事件在落盘成功后发出（数据内联全量清单 = 变更后的权威状态）
        var evt = Assert.IsType<AgentTodosChangedEvent>(Assert.Single(emitter.Emitted));
        Assert.Equal(3, evt.Todos.Count);
        Assert.Equal("call-1", evt.ToolCallId);
    }

    [Fact]
    public async Task ExecuteAsync_EchoesUpdatedListInToolResult()
    {
        // 回显是 System Prompt 注入快照 Turn 内冻结（prefix cache）的补偿通道：
        // 模型必须能在 tool result 里看到 mark 状态后的最新清单，否则多步任务中
        // 自认为的进度与注入视图长期不一致。
        var store = new InMemoryTodoStore();
        var tool = new TodoTool();

        var result = await tool.ExecuteAsync(
            BuildArgs(("Write design doc", "completed"), ("Run tests", "in_progress"), ("Ship release", "pending")),
            CreateContext(store, new RecordingEventEmitter()));

        Assert.False(result.IsError);
        var text = Text(result);
        Assert.Contains("1 pending, 1 in progress, 1 completed", text);
        Assert.Contains("- [completed] Write design doc", text);
        Assert.Contains("- [in_progress] Run tests", text);
        Assert.Contains("- [pending] Ship release", text);
    }

    [Fact]
    public async Task ExecuteAsync_WithInvalidInput_DoesNotEmitEvent()
    {
        var store = new InMemoryTodoStore();
        var emitter = new RecordingEventEmitter();
        var tool = new TodoTool();

        await tool.ExecuteAsync(BuildArgs(("Task", "bogus")), CreateContext(store, emitter));

        Assert.Null(store.Saved);
        Assert.Empty(emitter.Emitted);
    }

    [Fact]
    public async Task ExecuteAsync_WithEmptyArray_ClearsList()
    {
        var store = new InMemoryTodoStore();
        var tool = new TodoTool();

        var result = await tool.ExecuteAsync(BuildArgs(), CreateContext(store));

        Assert.False(result.IsError);
        var cleared = store.Saved!.Value;
        Assert.Empty(cleared.State.Todos);
        Assert.Contains("cleared", Text(result));
    }

    [Fact]
    public async Task ExecuteAsync_WithBlankContent_Fails()
    {
        var store = new InMemoryTodoStore();
        var tool = new TodoTool();

        var result = await tool.ExecuteAsync(BuildArgs(("   ", "pending")), CreateContext(store));

        Assert.True(result.IsError);
        Assert.Null(store.Saved);
    }

    [Fact]
    public async Task ExecuteAsync_WithUnknownStatus_Fails()
    {
        var store = new InMemoryTodoStore();
        var tool = new TodoTool();

        var result = await tool.ExecuteAsync(BuildArgs(("Do work", "doing")), CreateContext(store));

        Assert.True(result.IsError);
        Assert.Contains("invalid 'status'", Text(result));
        Assert.Null(store.Saved);
    }

    [Fact]
    public async Task ExecuteAsync_WithDuplicateContent_Fails()
    {
        var store = new InMemoryTodoStore();
        var tool = new TodoTool();

        var result = await tool.ExecuteAsync(
            BuildArgs(("Same task", "pending"), ("same task", "pending")),
            CreateContext(store));

        Assert.True(result.IsError);
        Assert.Contains("Duplicate", Text(result));
        Assert.Null(store.Saved);
    }

    [Fact]
    public async Task ExecuteAsync_OverItemCap_Fails()
    {
        var store = new InMemoryTodoStore();
        var tool = new TodoTool();

        var items = Enumerable.Range(1, TodoTool.MaxItems + 1)
            .Select(i => ($"Task {i}", "pending"))
            .ToArray();
        var result = await tool.ExecuteAsync(BuildArgs(items), CreateContext(store));

        Assert.True(result.IsError);
        Assert.Contains("too long", Text(result));
        Assert.Null(store.Saved);
    }

    [Fact]
    public async Task ExecuteAsync_WithUndeclaredArgument_Fails()
    {
        var store = new InMemoryTodoStore();
        var tool = new TodoTool();
        var args = BuildArgs(("Task", "pending"));
        args["priority"] = 1; // schema 外的未知字段：ToolArgumentReader 直接拒绝

        var result = await tool.ExecuteAsync(args, CreateContext(store));

        Assert.True(result.IsError);
        Assert.Null(store.Saved);
    }

    [Fact]
    public async Task ExecuteAsync_WithoutStore_Fails()
    {
        var tool = new TodoTool();

        var result = await tool.ExecuteAsync(BuildArgs(("Task", "pending")), CreateContext(null));

        Assert.True(result.IsError);
        Assert.Contains("not available", Text(result));
    }

    [Theory]
    [InlineData("pending", TodoStatus.Pending)]
    [InlineData("in_progress", TodoStatus.InProgress)]
    [InlineData("in-progress", TodoStatus.InProgress)]
    [InlineData("IN_PROGRESS", TodoStatus.InProgress)]
    [InlineData("completed", TodoStatus.Completed)]
    public void TryParseStatus_AcceptsKnownSpellings_WithCaseVariants(string raw, TodoStatus expected)
    {
        Assert.True(TodoTool.TryParseStatus(raw, out var status));
        Assert.Equal(expected, status);
    }

    private static string Text(ToolResult result) => Assert.IsType<TextBlock>(result.Content[0]).Text;

    private static Dictionary<string, object> BuildArgs(params (string Content, string Status)[] items)
    {
        var todos = items.Select(i => new { content = i.Content, status = i.Status });
        return new Dictionary<string, object>
        {
            ["todos"] = JsonSerializer.SerializeToElement(todos)
        };
    }

    private static ToolExecutionContext CreateContext(ITodoStore? store, IToolEventEmitter? emitter = null)
    {
        var services = new ServiceCollection();
        if (store is not null)
        {
            services.AddSingleton<ITodoStore>(store);
        }

        return new ToolExecutionContext
        {
            AgentId = "agent-1",
            ToolCallId = "call-1",
            SessionId = "sess-1",
            Events = emitter,
            Services = services.BuildServiceProvider()
        };
    }

    /// <summary>记录全部发射事件的桩。</summary>
    private sealed class RecordingEventEmitter : IToolEventEmitter
    {
        public List<AgentEvent> Emitted { get; } = [];

        public void Emit(AgentEvent evt) => Emitted.Add(evt);
    }

    /// <summary>记录最后保存状态（含会话 id）的内存桩。</summary>
    private sealed class InMemoryTodoStore : ITodoStore
    {
        public (TodoListState State, string SessionIdKey)? Saved { get; private set; }

        public Task<TodoListState?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(Saved?.State);

        public Task SaveAsync(string sessionId, TodoListState state, CancellationToken cancellationToken = default)
        {
            Saved = (state, sessionId);
            return Task.CompletedTask;
        }
    }
}
