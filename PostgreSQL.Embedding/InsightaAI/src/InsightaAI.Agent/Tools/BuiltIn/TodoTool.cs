using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Context.SystemPrompt;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage.Todos;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;

namespace InsightaAI.Agent.Tools.BuiltIn;

/// <summary>
/// write_todo 工具 — 会话级任务清单的整表替换（协议：content + status 三态，last-write-wins）。
/// 权威存储为会话目录下的 todos.json（经 <see cref="ITodoStore"/>，Agent 私有容器解析）；
/// 模型视图双通道：System Prompt 每轮注入快照（Turn 内冻结）+ 工具结果回显最新清单。
/// 存储未注册（无会话上下文）时显式报错，不静默 no-op。
/// </summary>
public class TodoTool : ITool
{
    /// <summary>整表条目上限：注入侧截断防 token，写入侧上限防病态清单撑爆状态文件与桌面渲染。</summary>
    public const int MaxItems = 100;

    public const string ToolName = TodoToolNames.Write;

    public string Name => ToolName;

    public ToolDefinition Definition { get; }

    /// <summary>
    /// Creates the tool. <paramref name="parallelToolExecution"/> only shapes the description:
    /// in sequential mode the "multiple in_progress items" allowance would be a permission
    /// the runtime cannot honour, so the rule states a single in_progress item instead.
    /// </summary>
    public TodoTool(bool parallelToolExecution = true)
    {
        var inProgressRule = parallelToolExecution
            ? "when tools run in parallel, several items may be in_progress at once; when they run sequentially, keep exactly one"
            : "keep exactly one item in_progress";

        Definition = new ToolDefinition
        {
            Name = Name,
            Description = $"""
                Write the session's task list as a whole table (replaces the previous list entirely; last write wins).
                Each item: content (short imperative) + status (pending / in_progress / completed).
                When to use: for any multi-step task (3+ steps), write the list FIRST, before starting any work;
                mark an item in_progress right before starting it, and completed immediately after finishing it;
                when new work emerges mid-task, add it to the list before doing it.
                An empty array explicitly clears the list.
                Rules: {inProgressRule};
                do NOT repeat the list in your reply after calling — the tool result echoes the updated list;
                skip this tool for tight loops like a failing test run.
                """,
            Schema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    todos = new
                    {
                        type = "array",
                        description = "The complete new todo list.",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                content = new { type = "string", description = "Short imperative task description." },
                                status = new
                                {
                                    type = "string",
                                    @enum = new[] { "pending", "in_progress", "completed" }
                                }
                            },
                            required = new[] { "content", "status" }
                        }
                    }
                },
                required = new[] { "todos" }
            })
        };
    }

    public async Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context)
    {
        var store = context.Services?.GetService<ITodoStore>();
        if (store is null)
        {
            return ToolResult.FromError("Todo storage is not available in this context (no session store registered).");
        }

        var sessionId = context.SessionId;
        if (string.IsNullOrEmpty(sessionId))
        {
            return ToolResult.FromError("Todo storage requires a session context.");
        }

        // —— 解析与校验（schema 层严格：未知字段在反序列化时丢弃，status 未知值在映射时报错）——
        List<TodoItem> items;
        try
        {
            var arguments = new ToolArgumentReader(Definition.Schema, args);
            var elements = arguments.GetArray("todos");

            if (elements.Length > MaxItems)
            {
                return ToolResult.FromError($"Todo list too long: {elements.Length} items (max {MaxItems}). Split the work into fewer, larger items.");
            }

            items = new List<TodoItem>(elements.Length);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in elements)
            {
                if (element.ValueKind is not JsonValueKind.Object)
                {
                    return ToolResult.FromError("Each todo item must be an object with 'content' and 'status'.");
                }

                var content = element.TryGetProperty("content", out var contentElement) &&
                              contentElement.ValueKind is JsonValueKind.String
                    ? contentElement.GetString()?.Trim()
                    : null;
                if (string.IsNullOrEmpty(content))
                {
                    return ToolResult.FromError("Todo item 'content' must be a non-empty string.");
                }

                if (!element.TryGetProperty("status", out var statusElement) ||
                    statusElement.ValueKind is not JsonValueKind.String ||
                    !TryParseStatus(statusElement.GetString(), out var status))
                {
                    return ToolResult.FromError($"Todo item '{content}' has an invalid 'status'. Expected: pending, in_progress or completed.");
                }

                if (!seen.Add(content))
                {
                    return ToolResult.FromError($"Duplicate todo content: '{content}'. Merge or differentiate the items.");
                }

                items.Add(new TodoItem { Content = content, Status = status });
            }
        }
        catch (ArgumentException ex)
        {
            // ToolArgumentReader 对类型不符或 schema 外的参数抛 ArgumentException
            return ToolResult.FromError($"Invalid todos argument: {ex.Message}");
        }

        // —— 权威落盘（先于工具结果返回；toolEnd 在此后发出，消费端读到的必是新状态）——
        var state = new TodoListState
        {
            Todos = items,
            UpdatedAt = DateTimeOffset.UtcNow,
            ToolCallId = context.ToolCallId
        };
        await store.SaveAsync(sessionId, state, context.CancellationToken);

        // 落盘成功后才发事件：事件 = 已确认的变更（数据内联全量清单，desktop 直接整表赋值）
        context.Events?.Emit(new AgentTodosChangedEvent
        {
            AgentId = context.AgentId,
            Todos = items,
            ToolCallId = context.ToolCallId
        });

        var (pending, inProgress, completed) = Count(items);
        var summary = items.Count == 0
            ? "Todo list cleared."
            : $"Todo list updated: {pending} pending, {inProgress} in progress, {completed} completed ({items.Count} total).";

        // tool result 回显新清单（Claude Code 同款）：模型从消息流拿到最新态，弥补
        // System Prompt 注入快照 Turn 内冻结（§3.4.3 / prefix cache）造成的视图滞后——
        // 多步任务中 mark 完状态后，下一轮模型能在 tool result 里看到自己的变更。
        var echo = items.Count == 0
            ? summary
            : summary + "\n\n" + TodoContextFormatter.FormatList(items);
        return ToolResult.FromText(echo);
    }

    internal static bool TryParseStatus(string? value, out TodoStatus status)
        => TodoStatusWire.TryFromWire(value, out status);

    internal static (int Pending, int InProgress, int Completed) Count(IReadOnlyList<TodoItem> items)
    {
        int pending = 0, inProgress = 0, completed = 0;
        foreach (var item in items)
        {
            switch (item.Status)
            {
                case TodoStatus.Pending:
                    pending++;
                    break;
                case TodoStatus.InProgress:
                    inProgress++;
                    break;
                case TodoStatus.Completed:
                    completed++;
                    break;
            }
        }
        return (pending, inProgress, completed);
    }
}
