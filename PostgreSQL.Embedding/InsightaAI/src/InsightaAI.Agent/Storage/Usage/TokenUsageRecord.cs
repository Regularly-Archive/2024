using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Storage.Usage;

/// <summary>
/// 一次 Agent Turn 的 token 用量持久化记录（usage-statistics-design.md §4，表 token_usages）。
/// Turn 结束时由 <see cref="Hooks.TokenUsageRecorderAgentHook"/> 自 AgentTurnEndEvent.Result.Usage 写入。
/// </summary>
public sealed record TokenUsageRecord
{
    /// <summary>记录 ID（Guid "N" 前 12 位，同 SessionRecord 惯例）。</summary>
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>所属会话 ID（落库时快照）。</summary>
    public required string SessionId { get; init; }

    /// <summary>项目 ID 快照；无项目上下文时为 null。</summary>
    public string? ProjectId { get; init; }

    /// <summary>用户感知的模型标签 "{provider}/{modelId}"，分组统计按此标签。</summary>
    public required string Model { get; init; }

    /// <summary>计费口径输入 token（Anthropic 含 cache_creation + cache_read）。</summary>
    public required int InputTokens { get; init; }

    /// <summary>输出 token。</summary>
    public required int OutputTokens { get; init; }

    /// <summary>缓存命中 token（input 子集）。</summary>
    public required int CacheHitTokens { get; init; }

    /// <summary>本 Turn 的主循环轮数（每轮一次主模型 LLM 调用，Σrounds = llmCalls）。</summary>
    public required int Rounds { get; init; }

    /// <summary>本 Turn 耗时（毫秒）。</summary>
    public required long DurationMs { get; init; }

    /// <summary>终态：completed | failed。</summary>
    public required string Status { get; init; }

    /// <summary>用量来源；v1 恒 "turn"，预留 title/summary/memory/vision。</summary>
    public string Source { get; init; } = "turn";

    /// <summary>UTC 创建时间，定长 "O" 格式（同 sessions 表纪律）。</summary>
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;

    /// <summary>由 Agent 层 TokenUsage + turn 元数据构造一条持久化记录。</summary>
    public static TokenUsageRecord FromTurn(
        string sessionId,
        string? projectId,
        string model,
        TokenUsage usage,
        int rounds,
        long durationMs,
        bool completed,
        DateTime? createdAt = null) => new()
        {
            SessionId = sessionId,
            ProjectId = string.IsNullOrEmpty(projectId) ? null : projectId,
            Model = model,
            InputTokens = usage.InputTokens,
            OutputTokens = usage.OutputTokens,
            CacheHitTokens = usage.CacheHitTokens,
            Rounds = rounds,
            DurationMs = durationMs,
            Status = completed ? "completed" : "failed",
            CreatedAt = createdAt ?? DateTime.UtcNow
        };
}
