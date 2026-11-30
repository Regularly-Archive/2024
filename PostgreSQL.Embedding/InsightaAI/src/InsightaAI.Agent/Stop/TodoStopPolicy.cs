using System.Globalization;
using InsightaAI.Agent.Context.SystemPrompt;
using InsightaAI.Agent.Prompts;
using InsightaAI.Agent.Storage;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Stop;

/// <summary>
/// 首个 Stop 判定策略（stop-decision-design.md §4.8）：todos.json 有 pending/in_progress
/// 项时拒绝收束。弱判定——防"清单滚出视野的遗忘"，不防"清空清单的偷懒"（模型自写自标，
/// 系统无从分辨；强判定属 Goal/无人值守线）。
/// </summary>
public sealed class TodoStopPolicy : IStopDecisionPolicy
{
    private readonly ITodoStore _todoStore;
    private readonly ILogger? _logger;

    public TodoStopPolicy(ITodoStore todoStore, ILogger? logger = null)
    {
        _todoStore = todoStore;
        _logger = logger;
    }

    public async Task<StopDecision> EvaluateAsync(StopEvaluationContext context, CancellationToken cancellationToken = default)
    {
        TodoListState? state;
        try
        {
            state = await _todoStore.LoadAsync(context.SessionId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // 取消传播对齐 loop 既有语义：OCE 是宿主中止信号，不是"策略异常放行"。
            throw;
        }
        catch (Exception ex)
        {
            // 读取失败不阻断收束（与 Layer 4E 注入快照同一纪律：todo 语义不阻断会话）。
            _logger?.LogWarning(ex,
                "[{SessionId}] TodoStopPolicy failed to load todos; allowing stop.",
                context.SessionId);
            return StopDecision.Allow;
        }

        // null = 从未写过；空清单 = 全部完成。两者都放行。
        if (state is null || state.Todos.Count == 0)
        {
            return StopDecision.Allow;
        }

        var unfinished = state.Todos
            .Where(t => t.Status is TodoStatus.Pending or TodoStatus.InProgress)
            .ToList();
        if (unfinished.Count == 0)
        {
            return StopDecision.Allow;
        }

        var listText = string.Join("\n", unfinished.Select(t => $"- [{TodoContextFormatter.StatusLabel(t.Status)}] {t.Content}"));
        var summary = $"todo: {unfinished.Count(t => t.Status == TodoStatus.Pending)} pending, " +
                      $"{unfinished.Count(t => t.Status == TodoStatus.InProgress)} in_progress";

        // 机制文本统一走 PromptTemplate（与 reached-max-rounds / todo-context 同族）；
        // 模板行尾由加载层规范化，代码侧不再依赖源文件行尾（TODO #53 模板化迁移）。
        var feedback = await PromptTemplate.RenderAsync("stop-nudge", new Dictionary<string, string>
        {
            ["unfinished_count"] = unfinished.Count.ToString(CultureInfo.InvariantCulture),
            ["todo_list"] = listText
        });

        return StopDecision.Reject(feedback, summary);
    }
}
