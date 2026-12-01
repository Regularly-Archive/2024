using InsightaAI.Agent.Stop;
using InsightaAI.LLM.Models;
using InsightaAI.LLM.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// StopDecisionPipeline 单测（stop-decision-design.md §4.4）：
/// 合并语义、Soft 上限、fail-open、null Feedback 兜底、长度截断、
/// 越界轮次防御、Hard 档 block 上限与 GiveUp 放行、空策略集合零变化。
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

    /// <summary>按调用序返回预设决策的可变 stub——测"轻推后补完再停"需要中途转向。</summary>
    private sealed class ScriptedPolicy(params StopDecision[] script) : IStopDecisionPolicy
    {
        public int Calls { get; private set; }

        public Task<StopDecision> EvaluateAsync(StopEvaluationContext context, CancellationToken cancellationToken = default)
        {
            var decision = script[Math.Min(Calls, script.Length - 1)];
            Calls++;
            return Task.FromResult(decision);
        }
    }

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
        Assert.Equal("todo: 2 pending", verdict.UnfinishedSummary);
        Assert.True(pipeline.SawRejection);
    }

    [Fact]
    public async Task Soft_SecondAskAfterNudge_AllowsWithStoppedAfterNudge()
    {
        var policy = new StubPolicy(StopDecision.Reject("unfinished work", "todo: 1 pending"));
        var pipeline = Pipeline(policy);

        var first = await pipeline.EvaluateAsync(2, 15, null);
        Assert.False(first.AllowStop);
        Assert.NotNull(first.InjectionMessage);

        var second = await pipeline.EvaluateAsync(3, 15, null);
        Assert.True(second.AllowStop);
        Assert.Equal(TurnEndReason.StoppedAfterNudge, second.ReasonHint);
        Assert.Equal("todo: 1 pending", second.UnfinishedSummary);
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
    public async Task RoundAtMaxToolRounds_AfterNudge_ReportsStoppedAfterNudge()
    {
        // pi review Major#2 回归锁：轻推后模型在最后一轮停（越界放行路径），
        // 收束原因必须是 StoppedAfterNudge，不得被越界防御抹平为 Natural。
        var policy = new StubPolicy(StopDecision.Reject("work", "todo: 1 pending"));
        var pipeline = Pipeline(policy);

        var nudged = await pipeline.EvaluateAsync(1, 15, null);
        Assert.False(nudged.AllowStop);

        var verdict = await pipeline.EvaluateAsync(15, 15, null);

        Assert.True(verdict.AllowStop);
        Assert.Equal(TurnEndReason.StoppedAfterNudge, verdict.ReasonHint);
        Assert.Equal("todo: 1 pending", verdict.UnfinishedSummary);
    }

    private static StopDecisionOptions HardOptions(params IStopDecisionPolicy[] policies) => new()
    {
        Mode = StopCheckMode.Hard,
        Policies = policies
    };

    [Fact]
    public async Task HardMode_Rejects_Until_Block_Limit_Then_GivesUp()
    {
        var policy = new StubPolicy(StopDecision.Reject("todo: 2 pending", "todo: 2 pending"));
        var pipeline = new StopDecisionPipeline(HardOptions(policy), SessionId);

        // Each EvaluateAsync re-asks the policies, so one rejection == one block.
        // blocks 1..2: still rejecting (nudge injection each time).
        for (var block = 1; block <= StopDecisionPipeline.MaxStopHookBlocks - 1; block++)
        {
            var verdict = await pipeline.EvaluateAsync(1, 15, null);
            Assert.False(verdict.AllowStop);
            Assert.NotNull(verdict.InjectionMessage);
        }

        Assert.Equal(StopDecisionPipeline.MaxStopHookBlocks - 1, policy.Calls);

        // block 3: give up -> allow + StopCheckGaveUp + summary passthrough
        var final = await pipeline.EvaluateAsync(1, 15, null);

        Assert.Equal(StopDecisionPipeline.MaxStopHookBlocks, policy.Calls);
        Assert.True(final.AllowStop);
        Assert.Equal(TurnEndReason.StopCheckGaveUp, final.ReasonHint);
        Assert.Equal("todo: 2 pending", final.UnfinishedSummary);
        Assert.Null(final.InjectionMessage);
    }

    [Fact]
    public async Task HardMode_BoundaryExit_Preserves_GaveUp_Reason()
    {
        // pi review Major#2 sibling: the model stops ON the last round after reaching
        // the block limit - the boundary defense must not flatten the reason to Natural.
        var policy = new StubPolicy(StopDecision.Reject("todo: 2 pending", "todo: 2 pending"));
        var pipeline = new StopDecisionPipeline(HardOptions(policy), SessionId);

        // Saturate the counter with MaxStopHookBlocks rejections first.
        for (var i = 0; i < StopDecisionPipeline.MaxStopHookBlocks; i++)
            await pipeline.EvaluateAsync(1, 15, null);

        // Then the model stops ON the boundary round: the boundary defense must not
        // flatten the already-saturated give-up reason to StoppedAfterNudge/Natural.
        var verdict = await pipeline.EvaluateAsync(15, 15, null);

        Assert.True(verdict.AllowStop);
        Assert.Equal(TurnEndReason.StopCheckGaveUp, verdict.ReasonHint);
    }

    [Fact]
    public async Task HardMode_PolicyAllows_NaturalReason_Stays()
    {
        // policies allowing the stop up front are not a give-up: reason stays Natural.
        var pipeline = new StopDecisionPipeline(HardOptions(new StubPolicy(StopDecision.Allow)), SessionId);

        var verdict = await pipeline.EvaluateAsync(1, 15, null);

        Assert.True(verdict.AllowStop);
        Assert.Equal(TurnEndReason.Natural, verdict.ReasonHint);
    }

    [Fact]
    public async Task HardMode_FreshPipeline_BoundaryRound_AllowsNatural_NoFabricatedGaveUp()
    {
        // Degenerate but legal: MaxToolRounds == 1 with an already-saturated give-up
        // cannot happen on a fresh pipeline (blockCount starts at 0), so the boundary
        // exit must fall back to Natural - the defense must not fabricate GaveUp.
        var policy = new StubPolicy(StopDecision.Reject("work"));
        var pipeline = new StopDecisionPipeline(HardOptions(policy), SessionId);

        var verdict = await pipeline.EvaluateAsync(1, 1, null);

        Assert.True(verdict.AllowStop); // boundary allow (round >= maxToolRounds)
        Assert.Equal(TurnEndReason.Natural, verdict.ReasonHint);
    }

    [Fact]
    public async Task HardMode_NudgedThenPoliciesAllow_Reports_Natural_Not_NudgedStop()
    {
        // pi 二轮 M2：Hard 下轻推后模型补完 todo 再停 -> policies 放行。NudgedStop 的
        // 语义是"大概率在等输入"，无人值守下不可能成立 -> 必须 Natural。
        var pipeline = new StopDecisionPipeline(
            HardOptions(new ScriptedPolicy(
                StopDecision.Reject("todo: 2 pending", "todo: 2 pending"),
                StopDecision.Reject("todo: 2 pending", "todo: 2 pending"),
                StopDecision.Allow)),
            SessionId);

        await pipeline.EvaluateAsync(1, 15, null); // nudge #1
        await pipeline.EvaluateAsync(1, 15, null); // nudge #2

        var verdict = await pipeline.EvaluateAsync(1, 15, null); // model finished work, stops

        Assert.True(verdict.AllowStop);
        Assert.Equal(TurnEndReason.Natural, verdict.ReasonHint);
        // summary 保留轻推阶段的拒绝记录（管线禁自编，Natural 收束不制造新 summary）；
        // desktop 按 reason 分派弹窗，Natural 不消费该字段。
        Assert.Equal("todo: 2 pending", verdict.UnfinishedSummary);
    }

    [Fact]
    public async Task HardMode_NudgedThenAllow_Still_GaveUp_At_BlockLimit()
    {
        // 对照：Hard 下轻推后再拒 -> 第三次 block 达上限，GiveUp 语义不被 Nudge 路径遮蔽。
        var pipeline = new StopDecisionPipeline(
            HardOptions(new ScriptedPolicy(
                StopDecision.Reject("todo: 2 pending", "todo: 2 pending"),
                StopDecision.Reject("todo: 2 pending", "todo: 2 pending"),
                StopDecision.Reject("todo: 2 pending", "todo: 2 pending"))),
            SessionId);

        await pipeline.EvaluateAsync(1, 15, null);
        await pipeline.EvaluateAsync(1, 15, null);

        var verdict = await pipeline.EvaluateAsync(1, 15, null);

        Assert.True(verdict.AllowStop);
        Assert.Equal(TurnEndReason.StopCheckGaveUp, verdict.ReasonHint);
        Assert.Equal("todo: 2 pending", verdict.UnfinishedSummary);
    }

    [Fact]
    public async Task AllowWithoutRejection_KeepsSummaryNull()
    {
        var pipeline = Pipeline(new StubPolicy(StopDecision.Allow));

        var verdict = await pipeline.EvaluateAsync(1, 15, null);

        Assert.True(verdict.AllowStop);
        Assert.Equal(TurnEndReason.Natural, verdict.ReasonHint);
        Assert.Null(verdict.UnfinishedSummary);
        Assert.Null(pipeline.UnfinishedSummary);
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
