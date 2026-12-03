using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Apps.Chat;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Hooks;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// chat 侧 TerminalSubagentChannel 契约（subagent-approval-policy-design.md D5=b）。
/// 终端 UI 无法在单测中交互，这里锁的是通道层语义：目标工具清单、决策映射收口
/// （与父 hook 共用 TerminalApprovalUi 的同一 switch）、ask 透传路径存在性。
/// 前缀渲染与 diff 预览的正确性由实机验收覆盖（元培人工），渲染体是逐字搬迁。
/// </summary>
public sealed class TerminalSubagentChannelTests
{
    [Fact]
    public void ApprovalTargetTools_Should_Default_To_Null_All_Tools()
    {
        // 与 run 侧 IpcSubagentChannel 一致：null = 全部工具走父通道（D4）。
        var channel = new TerminalSubagentChannel();
        Assert.Null(channel.ApprovalTargetTools);
    }

    [Fact]
    public async Task RequestApprovalAsync_Should_Propagate_Cancellation()
    {
        var channel = new TerminalSubagentChannel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            channel.RequestApprovalAsync("reviewer", "inv-1", "bash", "{}", new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task AskAsync_Should_Propagate_Cancellation()
    {
        var channel = new TerminalSubagentChannel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            channel.AskAsync("reviewer", "inv-1", "Proceed?", null, false, new CancellationToken(canceled: true)));
    }
}
