using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Todos;
using InsightaAI.Agent.Stop;
using Xunit;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// TodoStopPolicy 单测（stop-decision-design.md §4.8）：
/// null/空清单/全完成放行，pending/in_progress 拒绝，读失败放行（不阻断收束）。
/// </summary>
public class TodoStopPolicyTests
{
    private const string SessionId = "sess-todo-policy";

    private sealed class FakeTodoStore(TodoListState? state, Exception? throwOnLoad = null) : ITodoStore
    {
        public Task<TodoListState?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            if (throwOnLoad is not null)
            {
                throw throwOnLoad;
            }
            return Task.FromResult(state);
        }

        public Task SaveAsync(string sessionId, TodoListState state, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("not used in tests");
    }

    private static TodoListState State(params TodoItem[] items) => new() { Todos = items };

    private static async Task<StopDecision> EvaluateAsync(ITodoStore store, StopCheckMode mode = StopCheckMode.Soft) =>
        await new TodoStopPolicy(store).EvaluateAsync(new StopEvaluationContext
        {
            SessionId = SessionId,
            Mode = mode,
            Round = 2,
            MaxToolRounds = 15,
            NudgeCount = 0
        });

    [Fact]
    public async Task NullState_NeverWritten_AllowsStop()
    {
        var decision = await EvaluateAsync(new FakeTodoStore(null));
        Assert.True(decision.AllowStop);
    }

    [Fact]
    public async Task EmptyTodoList_AllowsStop()
    {
        var decision = await EvaluateAsync(new FakeTodoStore(State()));
        Assert.True(decision.AllowStop);
    }

    [Fact]
    public async Task AllCompleted_AllowsStop()
    {
        var decision = await EvaluateAsync(new FakeTodoStore(State(
            new TodoItem { Content = "done a", Status = TodoStatus.Completed },
            new TodoItem { Content = "done b", Status = TodoStatus.Completed })));
        Assert.True(decision.AllowStop);
    }

    [Fact]
    public async Task PendingItem_RejectsWithListAndSummary()
    {
        var decision = await EvaluateAsync(new FakeTodoStore(State(
            new TodoItem { Content = "write docs", Status = TodoStatus.Pending },
            new TodoItem { Content = "finish tests", Status = TodoStatus.InProgress })));

        Assert.False(decision.AllowStop);
        Assert.NotNull(decision.Feedback);
        Assert.Contains("write docs", decision.Feedback);
        Assert.Contains("finish tests", decision.Feedback);
        Assert.Contains("in_progress", decision.Feedback);
        // TODO #53：注入文本统一 LF——行尾规范已收敛到 PromptTemplate 加载层。
        Assert.DoesNotContain("\r", decision.Feedback, StringComparison.Ordinal);
        Assert.Equal("todo: 1 pending, 1 in_progress", decision.UnfinishedSummary);
    }

    [Fact]
    public async Task StoreThrows_FailsOpen_AllowsStop()
    {
        var decision = await EvaluateAsync(new FakeTodoStore(null, new IOException("disk gone")));
        Assert.True(decision.AllowStop);
    }

    [Fact]
    public async Task FeedbackListedItemsBoundedToUnfinished()
    {
        var decision = await EvaluateAsync(new FakeTodoStore(State(
            new TodoItem { Content = "completed task", Status = TodoStatus.Completed },
            new TodoItem { Content = "open task", Status = TodoStatus.Pending })));

        Assert.False(decision.AllowStop);
        Assert.DoesNotContain("completed task", decision.Feedback);
        Assert.Contains("open task", decision.Feedback);
    }

    [Fact]
    public async Task HardMode_Rejects_WithHardTemplate_NoAwaitInput()
    {
        // Hard 档模板：无"等输入/等回复"选项——无人值守时没收该出口。
        var decision = await EvaluateAsync(new FakeTodoStore(State(
            new TodoItem { Content = "deploy", Status = TodoStatus.Pending })), StopCheckMode.Hard);

        Assert.False(decision.AllowStop);
        Assert.NotNull(decision.Feedback);
        Assert.Contains("deploy", decision.Feedback);
        Assert.DoesNotContain("\r", decision.Feedback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HardMode_FeedbackText_DiffersFromSoft()
    {
        // 两个档位渲染不同模板（soft 提供"等输入"退路，hard 不提供）。
        var state = State(new TodoItem { Content = "ship it", Status = TodoStatus.Pending });
        var soft = await EvaluateAsync(new FakeTodoStore(state), StopCheckMode.Soft);
        var hard = await EvaluateAsync(new FakeTodoStore(state), StopCheckMode.Hard);

        Assert.NotEqual(soft.Feedback, hard.Feedback);
    }
}
