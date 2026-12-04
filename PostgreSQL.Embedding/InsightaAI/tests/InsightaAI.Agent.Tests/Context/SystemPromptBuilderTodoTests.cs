using InsightaAI.Agent.Context.SystemPrompt;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Todos;

namespace InsightaAI.Agent.Tests.Context;

/// <summary>
/// #35 路线 D+：write_todo 的模型只读视图（Layer 4E 注入节）。
/// </summary>
public sealed class SystemPromptBuilderTodoTests
{
    private static TodoItem Item(string content, TodoStatus status) => new() { Content = content, Status = status };

    [Fact]
    public async Task BuildAsync_WithoutTodoSnapshot_DoesNotInjectTodoSection()
    {
        var result = await SystemPromptBuilder.BuildAsync(new SystemPromptParams());

        Assert.DoesNotContain("Current Todo List", result);
    }

    [Fact]
    public async Task BuildAsync_WithTodoSnapshot_InjectsSectionWithItemsAndCounts()
    {
        var result = await SystemPromptBuilder.BuildAsync(new SystemPromptParams
        {
            TodoSnapshot = new[]
            {
                Item("Write design doc", TodoStatus.Completed),
                Item("Analyze storage layer", TodoStatus.InProgress)
            }
        });

        Assert.Contains("## Current Todo List", result);
        Assert.Contains("- [completed] Write design doc", result);
        Assert.Contains("- [in_progress] Analyze storage layer", result);
        Assert.Contains("2 item(s)", result);
        // 时序说明（§3.4.3）：模型应知道快照是 Turn 开始时的状态
        Assert.Contains("snapshot from the start", result, StringComparison.OrdinalIgnoreCase);
        // 防复述约束（§6.2 第 5 条）
        Assert.Contains("do not repeat the list", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BuildAsync_WithExplicitEmptyList_DoesNotInjectTodoSection()
    {
        var result = await SystemPromptBuilder.BuildAsync(new SystemPromptParams
        {
            TodoSnapshot = Array.Empty<TodoItem>()
        });

        Assert.DoesNotContain("Current Todo List", result);
    }
}
