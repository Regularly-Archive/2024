using InsightaAI.Agent.Context.SystemPrompt;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Todos;

namespace InsightaAI.Agent.Tests.Context;

public sealed class TodoContextInjectionOptionsTests
{
    private static readonly IReadOnlyList<TodoItem> Snapshot =
    [
        new TodoItem { Content = "Write design doc", Status = TodoStatus.Completed },
        new TodoItem { Content = "Write implementation", Status = TodoStatus.Pending }
    ];

    [Fact]
    public void ResolveSnapshot_Always_KeepsSnapshotEvenAfterChangeInTurn()
    {
        var options = new TodoContextInjectionOptions { Strategy = TodoInjectionStrategy.Always };

        Assert.Same(Snapshot, options.ResolveSnapshot(Snapshot, changedThisTurn: false));
        Assert.Same(Snapshot, options.ResolveSnapshot(Snapshot, changedThisTurn: true));
    }

    [Fact]
    public void ResolveSnapshot_OnDemand_InjectsBeforeChangeAndSkipsAfter()
    {
        var options = new TodoContextInjectionOptions { Strategy = TodoInjectionStrategy.OnDemand };

        Assert.Same(Snapshot, options.ResolveSnapshot(Snapshot, changedThisTurn: false));
        // 回显已在消息流中，再注入冻结快照会让同一清单出现两份
        Assert.Null(options.ResolveSnapshot(Snapshot, changedThisTurn: true));
    }

    [Fact]
    public void ResolveSnapshot_EmptyOrNullSnapshot_ReturnsNull()
    {
        foreach (var strategy in Enum.GetValues<TodoInjectionStrategy>())
        {
            var options = new TodoContextInjectionOptions { Strategy = strategy };

            Assert.Null(options.ResolveSnapshot(null, changedThisTurn: false));
            Assert.Null(options.ResolveSnapshot([], changedThisTurn: false));
        }
    }

    [Fact]
    public void Default_IsAlwaysInjectionWithDocumentedLimits()
    {
        var options = TodoContextInjectionOptions.Default;

        Assert.Equal(TodoInjectionStrategy.Always, options.Strategy);
        Assert.Equal(TodoContextInjectionOptions.DefaultMaxItemsFullList, options.MaxItemsFullList);
        Assert.True(options.IncludeCompleted);
    }
}
