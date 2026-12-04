using InsightaAI.Agent.Context.SystemPrompt;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Todos;

namespace InsightaAI.Agent.Tests.Context;

public sealed class TodoContextFormatterTests
{
    private static TodoItem Item(string content, TodoStatus status) => new() { Content = content, Status = status };

    [Fact]
    public void FormatListWithCounts_ShortList_ListsAllItemsWithCounts()
    {
        var todos = new[]
        {
            Item("Write design doc", TodoStatus.Completed),
            Item("Analyze storage layer", TodoStatus.InProgress),
            Item("Write implementation", TodoStatus.Pending)
        };

        var (list, counts) = TodoContextFormatter.FormatListWithCounts(todos);

        Assert.Contains("- [completed] Write design doc", list);
        Assert.Contains("- [in_progress] Analyze storage layer", list);
        Assert.Contains("- [pending] Write implementation", list);
        Assert.Equal("3 item(s) — 1 completed, 1 in progress, 1 pending", counts);
    }

    [Fact]
    public void FormatListWithCounts_LongList_CollapsesCompleted()
    {
        var todos = Enumerable.Range(1, 25)
            .Select(i => Item($"Task {i}", TodoStatus.Completed))
            .Concat(new[]
            {
                Item("Active task", TodoStatus.InProgress),
                Item("Next task", TodoStatus.Pending)
            })
            .ToList();

        var (list, counts) = TodoContextFormatter.FormatListWithCounts(todos);

        Assert.DoesNotContain("Task 1]", list); // 过早的 completed 行被折叠
        Assert.Contains("- [in_progress] Active task", list);
        Assert.Contains("- [pending] Next task", list);
        Assert.Contains("27 item(s)", counts);
        Assert.Contains("earlier completed items omitted", counts);
    }

    [Fact]
    public void FormatListWithCounts_LongList_KeepsMostRecentCompletedTail()
    {
        // 注入视图必须是 write_todo 回显的严格子集：折叠只裁掉过早的 completed，
        // 最近 CompletedTail 条始终可见，否则模型会重复已完成的工作。
        var todos = Enumerable.Range(1, 25)
            .Select(i => Item($"Task {i}", TodoStatus.Completed))
            .Concat(new[] { Item("Next task", TodoStatus.Pending) })
            .ToList();

        var (list, _) = TodoContextFormatter.FormatListWithCounts(todos);

        for (var i = 1; i <= 25 - TodoContextFormatter.CompletedTail; i++)
            Assert.DoesNotContain($"Task {i}]", list);

        for (var i = 25 - TodoContextFormatter.CompletedTail + 1; i <= 25; i++)
            Assert.Contains($"- [completed] Task {i}", list);
    }

    [Fact]
    public void FormatListWithCounts_ShortListWithCompletedTail_DoesNotClaimOmission()
    {
        // 未真正裁掉任何项时不得声称"omitted"——误导性文案比不折叠更糟。
        var todos = Enumerable.Range(1, 3)
            .Select(i => Item($"Task {i}", TodoStatus.Completed))
            .Append(Item("Next task", TodoStatus.Pending))
            .ToList();

        var (list, counts) = TodoContextFormatter.FormatListWithCounts(todos);

        Assert.Contains("- [completed] Task 1", list);
        Assert.DoesNotContain("omitted", counts);
    }

    [Fact]
    public void FormatListWithCounts_IncludeCompletedFalse_ListsOnlyOpenItems()
    {
        var todos = new[]
        {
            Item("Done already", TodoStatus.Completed),
            Item("Still open", TodoStatus.Pending)
        };

        var (list, counts) = TodoContextFormatter.FormatListWithCounts(todos, includeCompleted: false);

        Assert.DoesNotContain("Done already", list);
        Assert.Contains("- [pending] Still open", list);
        Assert.Contains("2 item(s)", counts);
    }

    [Fact]
    public void FormatList_ConvenienceForm_JoinsListAndCounts()
    {
        var (list, counts) = TodoContextFormatter.FormatListWithCounts(new[] { Item("Solo", TodoStatus.Pending) });
        var joined = TodoContextFormatter.FormatList(new[] { Item("Solo", TodoStatus.Pending) });

        Assert.Contains(list, joined);
        Assert.Contains(counts, joined);
    }

    [Fact]
    public void StatusLabel_MapsAllThreeStates()
    {
        Assert.Equal("pending", TodoContextFormatter.StatusLabel(TodoStatus.Pending));
        Assert.Equal("in_progress", TodoContextFormatter.StatusLabel(TodoStatus.InProgress));
        Assert.Equal("completed", TodoContextFormatter.StatusLabel(TodoStatus.Completed));
    }
}
