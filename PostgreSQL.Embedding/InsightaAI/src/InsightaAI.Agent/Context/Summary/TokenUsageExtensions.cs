using InsightaAI.Agent.Storage.Usage;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Context.Summary;

/// <summary>
/// 摘要模块的辅助调用记账扩展（usage-statistics-design.md §3.3 v1.1）。
/// Summary 模块自己的 TokenUsageExtensions：由一次标题/压缩摘要 LLM 响应构造
/// source=summary 的用量记录并落库（rounds=1，元培 2026-12-25 拍板）。
/// </summary>
public static class TokenUsageExtensions
{
    /// <summary>
    /// 记一笔 summary 用量账：usage 缺失不伪造 0 行；SessionId 空（子代理模板/测试装配）
    /// 防御跳过；写失败吞掉仅 Debug 输出，统计失败 ≠ 辅助调用失败；落库用
    /// CancellationToken.None（持久性语义，同 TokenUsageRecorderAgentHook 决策）。
    /// </summary>
    public static async Task FromSummary(
        this SummaryOptions options,
        LlmResponse response,
        long durationMs)
    {
        if (options.UsageStore is null || response.Usage is null || string.IsNullOrEmpty(options.SessionId))
            return;

        try
        {
            await options.UsageStore.AppendAsync(
                TokenUsageRecord.FromAuxiliary(
                    TokenUsageRecord.Sources.Summary,
                    options.SessionId!,
                    options.ProjectId,
                    options.Model,
                    response.Usage,
                    durationMs),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[SummaryService] Usage recording failed: {ex.Message}");
        }
    }
}
