using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.Local;
using System.Reflection;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// SimpleMcpConnectionPool 并发语义测试：
/// 并发冷启动只建连一次、等待者取消不清在途条目、赢家自身取消不提前释放创建 CTS、
/// 失败毒丸自清 + 重新建连。
/// 建连过程无 seam 注入，用 stdio 真实进程控制建连节奏（Windows 命令）；私有池状态经反射断言。
/// </summary>
public sealed class SimpleMcpConnectionPoolTests
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private static readonly TimeSpan EntryProbeTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ConcurrentColdStart_CreatesSingleConnection()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"pool-concurrent-{Guid.NewGuid():N}.txt");
        var script = Path.Combine(Path.GetTempPath(), $"pool-concurrent-{Guid.NewGuid():N}.cmd");
        await File.WriteAllTextAsync(script, $"@echo x >> \"{marker}\"\r\n@ping -n 30 127.0.0.1 > nul\r\n");
        var config = new McpServerConfig
        {
            Name = "pool-test-concurrent",
            Transport = "stdio",
            Command = script,
            Scope = "global",
        };

        await using var pool = new SimpleMcpConnectionPool();
        using var gate = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            gate.Wait();
            return pool.GetConnectionAsync(config);
        })).ToArray();
        gate.Set();

        try
        {
            // 回归锁定：GetOrAdd 的 value factory 允许并发执行多次，建连若写在其中会 spawn 多个进程。
            await WaitForMarkerAsync(marker, minimumLines: 1);
            await Task.Delay(500);

            Assert.Single(File.ReadAllLines(marker));
            Assert.Equal(1, ConnectionCount(pool));
        }
        finally
        {
            await pool.ClearAsync();
            try { await Task.WhenAll(tasks); } catch { }
            try { File.Delete(marker); } catch { }
            try { File.Delete(script); } catch { }
        }
    }

    [Fact]
    public async Task WaiterCancellation_KeepsInFlightEntry_AndWinnerCts()
    {
        await using var pool = new SimpleMcpConnectionPool();
        var config = HangingStdioConfig();

        // 赢家：GetOrAdd 同步完成，建连在途（stdio 静默挂住，initialize 无响应）。
        var winnerTask = pool.GetConnectionAsync(config);
        await WaitForEntryAsync(pool);
        await WaitForActiveCreationAsync(pool);

        // 等待者：预取消 token 立即抛 OCE，不得触碰共享条目（M1 分支 a：重复建连/覆盖赢家 CTS）。
        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pool.GetConnectionAsync(config, cancelledCts.Token));

        Assert.Equal(1, ConnectionCount(pool));
        Assert.True(HasActiveCreation(pool));

        await DrainAsync(pool, winnerTask);
    }

    [Fact]
    public async Task WinnerCancellation_WhileInFlight_KeepsCreationCts()
    {
        await using var pool = new SimpleMcpConnectionPool();
        var config = HangingStdioConfig();

        // 赢家自身等待被取消：任务在途时创建 CTS 不得立即 Dispose（M1 分支 b：
        // 提前 Dispose 会让在途 CreateClientAsync 持失效 token 运行）。
        using var callerCts = new CancellationTokenSource();
        var winnerTask = pool.GetConnectionAsync(config, callerCts.Token);
        await WaitForEntryAsync(pool);
        await WaitForActiveCreationAsync(pool);
        await callerCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => winnerTask);

        Assert.Equal(1, ConnectionCount(pool));
        Assert.True(HasActiveCreation(pool));

        await DrainAsync(pool, winnerTask);
    }

    [Fact]
    public async Task CreationFailure_RemovesEntry_AndRetriesFresh_OnNextCall()
    {
        await using var pool = new SimpleMcpConnectionPool();
        var config = FailingStdioConfig();

        // 建连失败：毒丸不缓存（条目移除），再次调用重新建连而非命中失败缓存。
        await Assert.ThrowsAnyAsync<Exception>(() => pool.GetConnectionAsync(config));
        Assert.Equal(0, ConnectionCount(pool));

        await Assert.ThrowsAnyAsync<Exception>(() => pool.GetConnectionAsync(config));
        Assert.Equal(0, ConnectionCount(pool));
    }

    // ---- helpers ----

    /// <summary>stdio 静默挂住：ping 重定向输出，进程存活但不响应 initialize 握手。</summary>
    private static McpServerConfig HangingStdioConfig() => new()
    {
        Name = "pool-test-hang",
        Transport = "stdio",
        Command = "cmd",
        Args = ["/c", "ping -n 90 127.0.0.1 > nul"],
        Scope = "global",
    };

    /// <summary>stdio 快速失败：进程立即退出，建连任务 fault。</summary>
    private static McpServerConfig FailingStdioConfig() => new()
    {
        Name = "pool-test-fail",
        Transport = "stdio",
        Command = "cmd",
        Args = ["/c", "exit 1"],
        Scope = "global",
    };

    private static int ConnectionCount(SimpleMcpConnectionPool pool)
    {
        var dict = GetField(pool, "_connections")!;
        return (int)dict.GetType().GetProperty("Count")!.GetValue(dict)!;
    }

    private static bool HasActiveCreation(SimpleMcpConnectionPool pool)
    {
        var dict = GetField(pool, "_connections")!;
        var values = (System.Collections.IEnumerable)dict.GetType().GetProperty("Values")!.GetValue(dict)!;
        var entry = values.Cast<object>().Single();
        return (bool)entry.GetType().GetProperty("HasActiveCreation")!.GetValue(entry)!;
    }

    private static object? GetField(object obj, string name)
        => obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(obj);

    /// <summary>轮询等待建连条目进入池中（GetOrAdd 同步完成，此处仅防御调度抖动），超时 fail。</summary>
    private static async Task WaitForEntryAsync(SimpleMcpConnectionPool pool)
    {
        var deadline = DateTime.UtcNow + EntryProbeTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (ConnectionCount(pool) == 1)
            {
                return;
            }
            await Task.Delay(20);
        }
        Assert.Fail("creation entry did not appear in pool within timeout");
    }

    private static async Task WaitForMarkerAsync(string marker, int minimumLines)
    {
        var deadline = DateTime.UtcNow + EntryProbeTimeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (File.Exists(marker) && File.ReadAllLines(marker).Length >= minimumLines)
                {
                    return;
                }
            }
            catch (IOException ex) when (ex.HResult == SharingViolation)
            {
                // The child can still be appending its startup marker when the file first appears.
            }

            await Task.Delay(20);
        }
        Assert.Fail("stdio process did not start within timeout");
    }

    /// <summary>等待建连侧登记 CTS（条目入池与 factory 执行之间有调度窗口）。</summary>
    private static async Task WaitForActiveCreationAsync(SimpleMcpConnectionPool pool)
    {
        var deadline = DateTime.UtcNow + EntryProbeTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (HasActiveCreation(pool))
            {
                return;
            }
            await Task.Delay(20);
        }
        Assert.Fail("creation CTS was not attached within timeout");
    }

    /// <summary>收尾：清池取消在途建连，再排空赢家任务异常，避免跨测试泄漏进程/未观察异常。</summary>
    private static async Task DrainAsync(SimpleMcpConnectionPool pool, Task winnerTask)
    {
        await pool.ClearAsync();
        try
        {
            await winnerTask;
        }
        catch
        {
            // 建连失败/取消均为预期终态。
        }
    }
}
