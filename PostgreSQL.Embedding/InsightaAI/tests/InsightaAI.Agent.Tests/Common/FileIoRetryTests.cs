using InsightaAI.Agent.Common;
using InsightaAI.Agent.Storage;

namespace InsightaAI.Agent.Tests.Storage;

/// <summary>
/// FileIoRetry 捕获过滤器测试（2026-11-18 会话索引竞态回归）：
/// File.Move(REPLACE_EXISTING) 遇外部进程（杀软/索引器）不含 FileShare.Delete 的句柄时，
/// Windows 报 ACCESS_DENIED → UnauthorizedAccessException。它不是 IOException 子类，
/// 过滤器若只捕 IOException，瞬时冲突会炸穿到调用方（run.failed）。
/// </summary>
public sealed class FileIoRetryTests
{
    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public void Run_RetriesTransientIoConflicts_UntilSuccess(Type exceptionType)
    {
        var attempts = 0;

        var result = FileIoRetry.Run(() =>
        {
            attempts++;
            if (attempts < 3)
                throw (Exception)Activator.CreateInstance(exceptionType, "Access to the path is denied.")!;
            return "ok";
        });

        Assert.Equal("ok", result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void Run_ExhaustsRetries_PropagatesLastUnauthorizedAccessException()
    {
        // 持续失败（如真实 ACL 问题）在 MaxAttempts(5) 次后上抛，退避总计 ~375ms。
        var attempts = 0;

        Assert.Throws<UnauthorizedAccessException>(() =>
            FileIoRetry.Run<string>(() =>
            {
                attempts++;
                throw new UnauthorizedAccessException("Access to the path is denied.");
            }));

        Assert.Equal(5, attempts);
    }
}
