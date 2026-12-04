using InsightaAI.Agent.Storage.Todos;

namespace InsightaAI.Agent.Context.SystemPrompt;

/// <summary>
/// Todo 清单注入 Layer 4E 的装配选项与注入决策。
/// </summary>
public sealed record TodoContextInjectionOptions
{
    /// <summary>注入侧清单全列上限（超过则折叠较早的 completed 项，见 <see cref="TodoContextFormatter"/>）。</summary>
    public const int DefaultMaxItemsFullList = 20;

    /// <summary>默认配置：始终注入、全列上限 20、包含 completed 项。</summary>
    public static TodoContextInjectionOptions Default { get; } = new();

    /// <summary>注入策略，默认 <see cref="TodoInjectionStrategy.Always"/>（保持既有行为）。</summary>
    public TodoInjectionStrategy Strategy { get; init; } = TodoInjectionStrategy.Always;

    /// <summary>注入侧清单全列上限；超过时折叠较早的 completed 项。</summary>
    public int MaxItemsFullList { get; init; } = DefaultMaxItemsFullList;

    /// <summary>是否在清单中列出 completed 项（false = 只列未完成项，completed 仅计入统计行）。</summary>
    public bool IncludeCompleted { get; init; } = true;

    /// <summary>
    /// 解析本次 System Prompt 应注入的 Todo 快照。
    /// </summary>
    /// <param name="snapshot">Turn 开始时读取的清单快照（null = 从未写过或已清空）。</param>
    /// <param name="changedThisTurn">本 Turn 内是否已发生过 todo 变更（即清单回显已在消息流中）。</param>
    /// <returns>
    /// 应注入的快照（null = 不注入清单本体）。
    /// <para>
    /// <see cref="TodoInjectionStrategy.Always"/>：始终返回原快照，含变更后的轮次
    /// ——冻结快照跨轮稳定，宿主选择该策略即接受清单与回显可能重复的代价。
    /// </para>
    /// <para>
    /// <see cref="TodoInjectionStrategy.OnDemand"/>：本 Turn 变更后返回 null，
    /// 回显是权威最新态，不再重复注入；未变更时注入快照，让模型无需先调工具即可看到清单。
    /// </para>
    /// </returns>
    public IReadOnlyList<TodoItem>? ResolveSnapshot(
        IReadOnlyList<TodoItem>? snapshot,
        bool changedThisTurn)
    {
        if (snapshot is null || snapshot.Count == 0)
        {
            return null;
        }

        return Strategy == TodoInjectionStrategy.OnDemand && changedThisTurn
            ? null
            : snapshot;
    }
}
