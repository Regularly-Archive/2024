using InsightaAI.Agent.Storage;

namespace InsightaAI.Agent.Context.SystemPrompt;

/// <summary>
/// todo 摘要的注入格式化（纯函数）。
/// 注入语义：只读视图，权威源是 todos.json；空/超限清单按 §3.4.2 截断策略渲染。
/// </summary>
public static class TodoContextFormatter
{
    /// <summary>
    /// 格式化为（清单行, 统计行）二元组——供 todo-context 模板的 {todo_list}/{counts} 占位符。
    /// </summary>
    public static (string List, string Counts) FormatListWithCounts(
        IReadOnlyList<TodoItem> todos,
        int maxItemsFullList = TodoContextInjectionOptions.DefaultMaxItemsFullList,
        bool includeCompleted = true)
    {
        var (pending, inProgress, completed) = Count(todos);
        var total = todos.Count;

        // 短清单全列（模型需要知道"做过什么"以避免重复工作）；长清单或显式排除时折叠 completed
        var collapseCompleted = !includeCompleted || total > maxItemsFullList;
        var visible = collapseCompleted
            ? todos.Where(t => t.Status != TodoStatus.Completed).ToList()
            : todos.ToList();

        var lines = string.Join("\n", visible.Select(t => $"- [{StatusLabel(t.Status)}] {t.Content}"));
        var counts = collapseCompleted
            ? $"{total} item(s) — {completed} completed, {inProgress} in progress, {pending} pending; completed items omitted"
            : $"{total} item(s) — {completed} completed, {inProgress} in progress, {pending} pending";

        return (lines, counts);
    }

    /// <summary>便捷形式：清单 + 空行 + 括号统计。</summary>
    public static string FormatList(
        IReadOnlyList<TodoItem> todos,
        int maxItemsFullList = TodoContextInjectionOptions.DefaultMaxItemsFullList,
        bool includeCompleted = true)
    {
        var (list, counts) = FormatListWithCounts(todos, maxItemsFullList, includeCompleted);
        return list + "\n\n(" + counts + ")";
    }

    public static string StatusLabel(TodoStatus status) => status switch
    {
        TodoStatus.InProgress => "in_progress",
        TodoStatus.Completed => "completed",
        _ => "pending"
    };

    private static (int Pending, int InProgress, int Completed) Count(IReadOnlyList<TodoItem> todos)
    {
        int pending = 0, inProgress = 0, completed = 0;
        foreach (var t in todos)
        {
            switch (t.Status)
            {
                case TodoStatus.Pending: pending++; break;
                case TodoStatus.InProgress: inProgress++; break;
                case TodoStatus.Completed: completed++; break;
            }
        }
        return (pending, inProgress, completed);
    }
}

/// <summary>注入装配选项（默认值即评审文档 §3.4.4 的推荐值）。</summary>
public sealed record TodoContextInjectionOptions
{
    /// <summary>超过该条数时 completed 项折叠为统计（注入侧截断，防 System Prompt 被长清单撑爆）。</summary>
    public const int DefaultMaxItemsFullList = 20;

    public bool Enabled { get; init; } = true;
    public int MaxItemsFullList { get; init; } = DefaultMaxItemsFullList;
    public bool IncludeCompleted { get; init; } = true;
}
