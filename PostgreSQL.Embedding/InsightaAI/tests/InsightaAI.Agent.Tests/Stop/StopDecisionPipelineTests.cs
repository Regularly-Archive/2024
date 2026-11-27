using InsightaAI.Agent.Stop;
using InsightaAI.LLM.Models;
using InsightaAI.LLM.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// StopDecisionPipeline 单测（stop-decision-design.md §4.4）：
/// 合并语义、Soft 上限、fail-open、null Feedback 兜底、长度截断、
/// 越界轮次防御、Hard 档过渡态拒绝、空策略集合零变化。
/// </summary>
public class StopDecisionPipelineTests
{
    private const string SessionId = "sess-stop-1";

    private static StopDecisionOptions Options(params IStopDecisionPolicy[] policies) => new()
    {
        Mode = StopCheckMode.Soft,
        Policies = policies
    };

    private static StopDecisionPipeline Pipeline(params IStopDecisionPolicy[] policies) =>
        new(Options(policies), SessionId);

    private sealed class StubPolicy(StopDecision decision) : IStopDecisionPolicy
    {
        public int Calls { get; private set; }

        public Task<StopDecision> EvaluateAsync(StopEvaluationContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(decision);
        }
    }

    private sealed class ThrowingPolicy : IStopDecisionPolicy
    {
        public Task<StopDecision> EvaluateAsync(StopEvaluationContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("boom");
    }

    private sealed class CancellingPolicy : IStopDecisionPolicy
    {
        public Task<StopDecision> EvaluateAsync(StopEvaluationContext context, CancellationToken cancellationToken = default)
            => throw new OperationCanceledException(cancellationToken);
    }

    [Fact]
    public async Task EmptyPolicies_AllowsStop_WithNaturalReason()
    {
        var pipeline = Pipeline();

        var verdict = await pipeline.EvaluateAsync(1, maxToolRounds: 15, lastAssistantMessage: null);

        Assert.True(verdict.AllowStop);
        Assert.Equal(TurnEndReason.Natural, verdict.ReasonHint);
        Assert.Null(verdict.InjectionMessage);
    }

    [Fact]
    public async Task MultipleRejections_MergeIntoSingleInjectionMessage()
    {
        var pipeline = Pipeline(
            new StubPolicy(StopDecision.Reject("todo: 2 pending", "todo: 2 pending")),
            new StubPolicy(StopDecision.Reject("inbox has 1 new message", "inbox: 1")));

        var verdict = await pipeline.EvaluateAsync(3, 15, null);

        Assert.False(verdict.AllowStop);
        Assert.NotNull(verdict.InjectionMessage);

        var injection = verdict.InjectionMessage!;
        Assert.Equal(MessageRole.User, injection.Role);
        Assert.Equal(MessageSource.SystemInjection, injection.Source);
        var text = Assert.IsType<TextBlock>(injection.Content.Single()).Text;
        Assert.Contains("<system-reminder>", text);
        Assert.Contains("</system-reminder>", text);
        Assert.Contains("todo: 2 pending", text);
        Assert.Contains("inbox has 1 new message", text);
        Assert.Equal("todo: 2 pending", verdict.UnfinishedWorkSummary);
        Assert.True(pipeline.SawRejection);
    }

    [Fact]
    public async Task Soft_SecondAskAfterNudge_AllowsWithNudgedThenStopped()
    {
        var policy = new StubPolicy(StopDecision.Reject("unfinished work", "todo: 1 pending"));
        var pipeline = Pipeline(policy);

        var first = await pipeline.EvaluateAsync(2, 15, null);
        Assert.False(first.AllowStop);
        Assert.NotNull(first.InjectionMessage);

        var second = await pipeline.EvaluateAsync(3, 15, null);
        Assert.True(second.AllowStop);
        Assert.Equal(TurnEndReason.NudgedThenStopped, second.ReasonHint);
        Assert.Equal("todo: 1 pending", second.UnfinishedWorkSummary);
    }

    [Fact]
    public async Task PolicyException_FailsOpen_AsAllowStop()
    {
        var pipeline = Pipeline(new ThrowingPolicy());

        var verdict = await pipeline.EvaluateAsync(1, 15, null);

        Assert.True(verdict.AllowStop);
        Assert.False(pipeline.SawRejection);
    }

    [Fact]
    public async Task PolicyCancellation_Propagates_NotFailOpen()
    {
        // pi 二轮 nit：OCE 是宿主中止信号，不按 fail-open 吞成 AllowStop
        var pipeline = Pipeline(new CancellingPolicy());

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => pipeline.EvaluateAsync(1, 15, null, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task NullFeedback_GetsFallbackText()
    {
        var pipeline = Pipeline(new StubPolicy(new StopDecision { AllowStop = false }));

        var verdict = await pipeline.EvaluateAsync(1, 15, null);

        Assert.False(verdict.AllowStop);
        var text = Assert.IsType<TextBlock>(verdict.InjectionMessage!.Content.Single()).Text;
        Assert.Contains("unfinished work", text);
    }

    [Fact]
    public async Task OverlongFeedback_TruncatedToLimit()
    {
        var longFeedback = new string('x', StopDecisionPipeline.MaxFeedbackLength + 100);
        var pipeline = Pipeline(new StubPolicy(StopDecision.Reject(longFeedback)));

        var verdict = await pipeline.EvaluateAsync(1, 15, null);
        var text = Assert.IsType<TextBlock>(verdict.InjectionMessage!.Content.Single()).Text;

        // 精确锁定截断语义：正文 = MaxFeedbackLength 个字符 + 省略号，包裹标签完整
        var expected = StopDecisionPipeline.ReminderOpenTag + "\n"
            + new string('x', StopDecisionPipeline.MaxFeedbackLength) + "…\n"
            + StopDecisionPipeline.ReminderCloseTag;
        Assert.Equal(expected, text);
    }

    [Fact]
    public async Task RoundAtMaxToolRounds_DefensiveAllow()
    {
        var policy = new StubPolicy(StopDecision.Reject("work", "todo: 1 pending"));
        var pipeline = Pipeline(policy);

        var verdict = await pipeline.EvaluateAsync(15, 15, null);

        Assert.True(verdict.AllowStop);
        Assert.Equal(0, policy.Calls);
        Assert.Equal(TurnEndReason.Natural, verdict.ReasonHint);
    }

    [Fact]
    public async Task RoundAtMaxToolRounds_AfterNudge_ReportsNudgedThenStopped()
    {
        // pi review Major#2 回归锁：轻推后模型在最后一轮停（越界放行路径），
        // 收束原因必须是 NudgedThenStopped，不得被越界防御抹平为 Natural。
        var policy = new StubPolicy(StopDecision.Reject("work", "todo: 1 pending"));
        var pipeline = Pipeline(policy);

        var nudged = await pipeline.EvaluateAsync(1, 15, null);
        Assert.False(nudged.AllowStop);

        var verdict = await pipeline.EvaluateAsync(15, 15, null);

        Assert.True(verdict.AllowStop);
        Assert.Equal(TurnEndReason.NudgedThenStopped, verdict.ReasonHint);
        Assert.Equal("todo: 1 pending", verdict.UnfinishedWorkSummary);
    }

    [Fact]
    public void HardMode_ConstructorThrows_TransitionGuard()
    {
        var options = new StopDecisionOptions
        {
            Mode = StopCheckMode.Hard,
            Policies = [new StubPolicy(StopDecision.Reject("work"))]
        };

        Assert.Throws<NotSupportedException>(() => new StopDecisionPipeline(options, SessionId));
    }

    [Fact]
    public async Task AllowWithoutRejection_KeepsSummaryNull()
    {
        var pipeline = Pipeline(new StubPolicy(StopDecision.Allow));

        var verdict = await pipeline.EvaluateAsync(1, 15, null);

        Assert.True(verdict.AllowStop);
        Assert.Equal(TurnEndReason.Natural, verdict.ReasonHint);
        Assert.Null(verdict.UnfinishedWorkSummary);
        Assert.Null(pipeline.UnfinishedWorkSummary);
    }

    [Fact]
    public void ProjectionInjection_CarriesSourceAndReminderTags()
    {
        var pipeline = Pipeline();

        var message = pipeline.CreateProjectionInjection("max rounds reached; summarize.");

        Assert.Equal(MessageRole.User, message.Role);
        Assert.Equal(MessageSource.SystemInjection, message.Source);
        var text = Assert.IsType<TextBlock>(message.Content.Single()).Text;
        Assert.StartsWith(StopDecisionPipeline.ReminderOpenTag, text);
        Assert.EndsWith(StopDecisionPipeline.ReminderCloseTag, text);
    }
}
