using InsightaAI.Agent.Harness.Local;

namespace InsightaAI.Agent.Tests.Tools;

/// <summary>
/// LocalShellExecutor 超时兜底：桌面端（Percho）无人值守，挂死的命令必须被终止
/// 且保留已产生的输出（设计定论见 percho-kernel-swap-design.md P2.3 前置项）。
/// </summary>
public sealed class LocalShellExecutorTests
{
    [Fact]
    public async Task Timeout_TerminatesProcessAndPreservesPartialOutput()
    {
        // 3s 而非 1s：Windows PowerShell 5.1 重定向 stdout 的缓冲刷新延迟约 1-2s，
        // 1s 超时会赶在刷新前杀进程，导致"保留部分输出"断言随机失败（实测 2s 起稳定）。
        var executor = new LocalShellExecutor(TimeSpan.FromSeconds(3));

        var result = await executor.ExecuteAsync("echo before-timeout; sleep 30");

        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("before-timeout", result.Stdout);
        // sleep 30 未被超时终止时 Duration 至少 30s；被杀则 ~3s。
        Assert.True(result.Duration < TimeSpan.FromSeconds(25),
            $"expected the process to be killed by the timeout, duration was {result.Duration}");
    }

    [Fact]
    public async Task ExternalCancellation_ThrowsOperationCanceled()
    {
        var executor = new LocalShellExecutor(TimeSpan.FromMinutes(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        // WaitForExitAsync 取消时抛子类 TaskCanceledException；生产 catch 按兼容类型匹配，
        // 语义仍是 OperationCanceledException 传播。
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteAsync(
            "sleep 30",
            cancellationToken: cts.Token));
    }

    [Fact]
    public async Task CommandWithinTimeout_CompletesNormally()
    {
        var executor = new LocalShellExecutor(TimeSpan.FromSeconds(30));

        var result = await executor.ExecuteAsync("echo ok");

        Assert.False(result.TimedOut);
        Assert.True(result.Success);
        Assert.Equal("ok", result.Stdout);
    }
}
