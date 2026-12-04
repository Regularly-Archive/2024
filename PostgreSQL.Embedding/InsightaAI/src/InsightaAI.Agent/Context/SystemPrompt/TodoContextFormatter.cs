using InsightaAI.Agent.Storage.Todos;

namespace InsightaAI.Agent.Context.SystemPrompt;


/// <summary>
/// todo 摘要的注入格式化（纯函数）。
/// 注入语义：只读视图，权威源是 todos.json；空/超限清单按 §3.4.2 截断策略渲染。
/// </summary>
public static class TodoContextFormatter
{
    /// <summary>
    /// 清单全列上限（默认 20）。超过该条数时折叠较早的 completed 项，仅保留最近
    /// <see cref="CompletedTail"/> 条——注入侧截断防 System Prompt 被长清单撑爆。
    /// </summary>
    public const int DefaultMaxItemsFullList = 20;

    /// <summary>
    /// 折叠时保留的最近 completed 条数。注入与回显共用同一截断口径：
    /// write_todo 回显全量清单，注入视图必须是其子集，避免模型收到矛盾信号。
    /// </summary>
    public const int CompletedTail = 5;

    /// <summary>
    /// 格式化为（清单行, 统计行）二元组——供 todo-context 模板的 {todo_list}/{counts} 占位符。
    /// </summary>
    public static (string List, string Counts) FormatListWithCounts(
        IReadOnlyList<TodoItem> todos,
        int maxItemsFullList = DefaultMaxItemsFullList,
        bool includeCompleted = true)
    {
        var (pending, inProgress, completed) = Count(todos);
        var total = todos.Count;

        // 短清单全列（模型需要知道"做过什么"以避免重复工作）；长清单折叠较早的 completed，
        // 但始终保留最近 CompletedTail 条 completed——注入视图必须 ⊆ 回显视图（write_todo 回显全量清单），
        // 否则 System Prompt 说"completed 省略了"而工具结果列出全部，模型会收到矛盾信号并重复已完成的步骤。
        // 显式排除 completed（IncludeCompleted=false）时不保留尾部——那是完整语义请求，必须尊重；
        // 尾部保留只属于「长清单折叠」路径（防 System Prompt 撑爆，但最近进展仍需可见）。
        var collapseCompleted = total > maxItemsFullList && includeCompleted;
        IReadOnlyList<TodoItem>? visible;
        if (!collapseCompleted)
        {
            visible = includeCompleted
                ? todos.ToList()
                : todos.Where(item => item.Status != TodoStatus.Completed).ToList();
        }
        else
        {
            // 最近 CompletedTail 条 completed（按清单顺序）始终保留——注入视图必须 ⊆ 回显视图
            var keepFrom = todos
                .Select((item, index) => (Item: item, Index: index))
                .Where(x => x.Item.Status == TodoStatus.Completed)
                .Select(x => x.Index)
                .TakeLast(CompletedTail)
                .ToList();
            var keepSet = new HashSet<int>(keepFrom);
            visible = todos
                .Where((_, index) => todos[index].Status != TodoStatus.Completed || keepSet.Contains(index))
                .ToList();
        }

        var lines = string.Join("\n", visible.Select(t => $"- [{StatusLabel(t.Status)}] {t.Content}"));
        var counts = collapseCompleted && completed > CompletedTail
            ? $"{total} item(s) — {completed} completed (earlier completed items omitted), {inProgress} in progress, {pending} pending"
            : $"{total} item(s) — {completed} completed, {inProgress} in progress, {pending} pending";

        return (lines, counts);
    }

    /// <summary>便捷形式：清单 + 空行 + 括号统计。</summary>
    public static string FormatList(
        IReadOnlyList<TodoItem> todos,
        int maxItemsFullList = DefaultMaxItemsFullList,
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
