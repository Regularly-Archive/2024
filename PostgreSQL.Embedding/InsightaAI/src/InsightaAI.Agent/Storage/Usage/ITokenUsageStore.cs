namespace InsightaAI.Agent.Storage.Usage;

/// <summary>
/// Token 用量存储契约（usage-statistics-design.md §5.1）。
/// writer（hook）与 reader（usage 命令）共享同一抽象，测试可注入临时库路径实现。
/// </summary>
public interface ITokenUsageStore
{
    /// <summary>追加一条 turn 级用量记录。</summary>
    Task AppendAsync(TokenUsageRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// 区间累计与可选分桶时序序列。
    /// from/to 均为 UTC（闭区间）；bucket 为 null 时仅返回 totals（无 series）。
    /// 合法 bucket：15min | 1h | 1d | 1w | 1mo。
    /// </summary>
    Task<TokenUsageSummary> SummaryAsync(
        DateTime from,
        DateTime to,
        string? bucket = null,
        string? projectId = null,
        string? sessionId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按维度取区间内用量 Top N。
    /// dimension 为 session | model | project；排序键 input+output 降序，并列按 key 字典序。
    /// </summary>
    Task<IReadOnlyList<TokenUsageTopItem>> TopAsync(
        string dimension,
        DateTime from,
        DateTime to,
        int limit = 10,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按 source 聚合区间 token 总量（turn | summary | vision；含 failed 行——成本已发生）。
    /// tokens = SUM(input_tokens) + SUM(output_tokens)（缓存命中是 input 子集，不重复计）；
    /// 不做 status 过滤（与 summary/top 全量口径一致）；排序 tokens 降序，并列按 source 字典序。
    /// 只给原始聚合——share 由命令层投影派生（usage-statistics-design §6.4 v9）。
    /// </summary>
    Task<IReadOnlyList<TokenUsageSourceItem>> SourcesAsync(
        DateTime from,
        DateTime to,
        string? projectId = null,
        string? sessionId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>区间累计用量。</summary>
public sealed record TokenUsageTotals(
    long InputTokens,
    long OutputTokens,
    long CacheHitTokens,
    int Turns,
    int Rounds)
{
    /// <summary>缓存命中率（input 为 0 时为 0）。</summary>
    public double CacheHitRatio => InputTokens > 0 ? (double)CacheHitTokens / InputTokens : 0;
}

/// <summary>一个时间桶内的用量；from/to 为裁剪到查询窗口后的有效展示区间（UTC）。</summary>
public sealed record TokenUsageBucket(
    DateTime From,
    DateTime To,
    long InputTokens,
    long OutputTokens,
    long CacheHitTokens,
    int Turns,
    int Rounds)
{
    /// <summary>缓存命中率（input 为 0 时为 0）。</summary>
    public double CacheHitRatio => InputTokens > 0 ? (double)CacheHitTokens / InputTokens : 0;
}

/// <summary>summary 查询结果。</summary>
public sealed record TokenUsageSummary(
    DateTime From,
    DateTime To,
    TokenUsageTotals Totals,
    IReadOnlyList<TokenUsageBucket>? Series);

/// <summary>Top N 单项。</summary>
public sealed record TokenUsageTopItem(
    string Key,
    long InputTokens,
    long OutputTokens,
    long CacheHitTokens,
    int Turns,
    /// <summary>session 维度：会话标题（null = 会话未命名或关联不到；是否已删除看 Deleted）。</summary>
    string? Title = null,
    /// <summary>session 维度：用量行 model 快照（t.model，恒有值）；与 --by model 分组口径一致。</summary>
    string? Model = null,
    /// <summary>project 维度：项目名称（null = 无名称或关联不到；是否已删除看 Deleted）。</summary>
    string? ProjectName = null,
    /// <summary>
    /// 关联表存在但 LEFT JOIN 未命中 = 会话/项目已删除（true）。
    /// 降级路径（join 表不存在）不算 deleted：无表可关联 ≠ 已删除。
    /// </summary>
    bool Deleted = false)
{
    /// <summary>缓存命中率（input 为 0 时为 0）。</summary>
    public double CacheHitRatio => InputTokens > 0 ? (double)CacheHitTokens / InputTokens : 0;
}

/// <summary>按 source 聚合的单项（sources 命令数据源；tokens = input+output，share 由命令层投影派生）。</summary>
public sealed record TokenUsageSourceItem(
    string Source,
    long Tokens);
