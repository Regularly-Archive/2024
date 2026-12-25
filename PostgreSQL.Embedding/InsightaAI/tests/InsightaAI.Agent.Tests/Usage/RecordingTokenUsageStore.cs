using InsightaAI.Agent.Storage.Usage;

namespace InsightaAI.Agent.Tests.Usage;

/// <summary>
/// 只记录 AppendAsync 的内存 ITokenUsageStore：供服务级记账测试（SummaryService/VisionService）
/// 断言写入行。查询方法不支持（记账测试不查询）。OnAppend 可注入异常验证「统计失败不影响调用」。
/// </summary>
internal sealed class RecordingTokenUsageStore : ITokenUsageStore
{
    public List<TokenUsageRecord> Records { get; } = [];

    /// <summary>每次 AppendAsync 收到的 CancellationToken（验证落库用 CancellationToken.None）。</summary>
    public List<CancellationToken> CapturedTokens { get; } = [];

    /// <summary>设置后 AppendAsync 抛出该异常（验证吞异常语义）。</summary>
    public Exception? AppendError { get; set; }

    public Task AppendAsync(TokenUsageRecord record, CancellationToken cancellationToken = default)
    {
        CapturedTokens.Add(cancellationToken);
        if (AppendError is not null)
            throw AppendError;
        Records.Add(record);
        return Task.CompletedTask;
    }

    public Task<TokenUsageSummary> SummaryAsync(
        DateTime from, DateTime to, string? bucket = null, string? projectId = null,
        string? sessionId = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<TokenUsageTopItem>> TopAsync(
        string dimension, DateTime from, DateTime to, int limit = 10,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<TokenUsageSourceItem>> SourcesAsync(
        DateTime from, DateTime to, string? projectId = null,
        string? sessionId = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}
