using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Harness.Local;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Tools;
using InsightaAI.Agent.Tools.BuiltIn;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace InsightaAI.Agent.Tests.Tools;

/// <summary>
/// #59 同文件竞态防护（tool-args-and-file-serialization-design.md §2/§3 Phase 3）：
/// 执行器同文件分桶（纯函数 + 行为级）、FileMutationGate 互斥语义、
/// write_file RecordRead 语义（write→edit 直通、append 读回全文）。
/// </summary>
public sealed class ParallelFileBucketTests
{
    private static ToolCallBlock Call(string name, object args, string id = "call_1") => new()
    {
        Id = id,
        Name = name,
        Arguments = JsonSerializer.SerializeToElement(args)
    };

    // ---------- 分桶纯函数 ----------

    [Fact]
    public void BucketByFile_SameFileCalls_ShareBucket_KeepingOrder()
    {
        var calls = new[]
        {
            Call("write_file", new { file_path = @"C:\tmp\a.txt", content = "1" }, "c1"),
            Call("read_file", new { file_path = @"c:\TMP\A.TXT" }, "c2"),
            Call("edit_file", new { file_path = @"C:\tmp\a.txt", old_string = "1", new_string = "2" }, "c3"),
        };

        var buckets = ToolCallExecutor.BucketByFile(calls);

        // 三个调用路径相同（大小写差异归一）→ 单桶且保持原始顺序
        var fileBucket = Assert.Single(buckets);
        Assert.Equal(new[] { "c1", "c2", "c3" }, fileBucket.Select(c => c.Id));
    }

    [Fact]
    public void BucketByFile_NonFileTools_And_UnresolvableCalls_AreSoloBuckets()
    {
        var calls = new[]
        {
            Call("bash", new { command = "echo hi" }, "b1"),
            Call("write_file", new { }, "b2"),                    // 空参（截断产物）→ 不强行归桶
            Call("write_file", new { file_path = "a.txt", content = "x" }, "b3"),
            Call("web_search", new { query = "q" }, "b4"),
        };

        var buckets = ToolCallExecutor.BucketByFile(calls);

        Assert.Equal(4, buckets.Count);
        Assert.All(buckets, b => Assert.Single(b));
    }

    [Fact]
    public void BucketByFile_DifferentFiles_GoToDifferentBuckets()
    {
        var calls = new[]
        {
            Call("write_file", new { file_path = @"C:\tmp\a.txt", content = "1" }, "d1"),
            Call("edit_file", new { file_path = @"C:\tmp\b.txt", old_string = "x", new_string = "y" }, "d2"),
        };

        var buckets = ToolCallExecutor.BucketByFile(calls);

        Assert.Equal(2, buckets.Count);
    }

    // ---------- FileMutationGate 互斥 ----------

    [Fact]
    public async Task Gate_SameKey_SerializesConcurrentEntrants()
    {
        var gate = new FileMutationGate();
        var key = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "gate-same.txt"));
        var insideGate = 0;
        var overlapObserved = false;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Task.Run(async () =>
        {
            using var _ = await gate.EnterAsync(key);
            insideGate++;
            firstEntered.SetResult();
            await Task.Delay(80);
            insideGate--;
        });

        var second = Task.Run(async () =>
        {
            await firstEntered.Task;
            using var _ = await gate.EnterAsync(key);
            // 第一个尚未退出（Delay 80ms 内）即进入 → 说明锁没生效
            if (insideGate > 0)
            {
                overlapObserved = true;
            }
        });

        await Task.WhenAll(first, second);

        Assert.False(overlapObserved);
    }

    [Fact]
    public async Task Gate_DifferentKeys_AreIndependent()
    {
        var gate = new FileMutationGate();
        using var leaseA = await gate.EnterAsync(Path.GetFullPath(@"C:\tmp\a.txt"));
        // 不同键不阻塞：直接进入不等待
        using var leaseB = await gate.EnterAsync(Path.GetFullPath(@"C:\tmp\b.txt"));
        Assert.NotSame(leaseA, leaseB);
    }

    [Fact]
    public async Task Gate_CancelledWait_DoesNotHoldLease()
    {
        var gate = new FileMutationGate();
        var key = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "gate-cancel.txt"));
        // 手动管理租约（不能用 using + Dispose 双释放——SemaphoreFullException）
        var lease = await gate.EnterAsync(key);

        using var cts = new CancellationTokenSource();
        var waitTask = gate.EnterAsync(key, cts.Token);
        cts.Cancel(); // WaitAsync 挂起时取消

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);
        // 取消者未持有信号量：释放主租约后应可立即再次进入（计数未泄漏）
        lease.Dispose();
        var reAcquire = await gate.EnterAsync(key);
        Assert.NotNull(reAcquire);
        reAcquire.Dispose();
    }

    // ---------- 行为级：write 记入 readState → edit 直通 ----------

    private static (FileWriteTool Write, FileEditTool Edit) CreateFileTools()
    {
        var fileSystem = new LocalFileSystem();
        var validator = new LocalPathValidator();
        var readState = new FileReadState();
        var gate = new FileMutationGate();
        return (
            new FileWriteTool(fileSystem, validator, readState, gate),
            new FileEditTool(fileSystem, validator, readState, gate));
    }

    private static ToolExecutionContext Ctx() => new() { AgentId = "test", ToolCallId = "call_x" };

    private static IDictionary<string, object> Args(object anonymous)
    {
        var json = JsonSerializer.Serialize(anonymous);
        var element = JsonSerializer.Deserialize<JsonElement>(json);
        var dict = new Dictionary<string, object>();
        foreach (var prop in element.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString()!,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => prop.Value.GetDouble(),
                _ => prop.Value.GetRawText()
            };
        }
        return dict;
    }

    private static string TextOf(ToolResult result) =>
        result.Content.OfType<TextBlock>().Single().Text;

    [Fact]
    public async Task WriteFile_ThenEdit_WithoutReread_Succeeds()
    {
        var path = Path.Combine(Path.GetTempPath(), $"insighta-wgate-{Guid.NewGuid():N}.txt");
        try
        {
            var (write, edit) = CreateFileTools();

            var writeResult = await write.ExecuteAsync(Args(new { file_path = path, content = "alpha beta" }), Ctx());
            Assert.False(writeResult.IsError, TextOf(writeResult));

            // 旧实现 write 不参与 FileReadState：edit 会 not_read_yet。现在直通。
            var editResult = await edit.ExecuteAsync(
                Args(new { file_path = path, old_string = "alpha", new_string = "gamma" }), Ctx());
            Assert.False(editResult.IsError, TextOf(editResult));
            Assert.Contains("gamma beta", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task AppendFile_RecordsFullContent_ForSubsequentEdit()
    {
        var path = Path.Combine(Path.GetTempPath(), $"insighta-wgate-{Guid.NewGuid():N}.txt");
        try
        {
            var (write, edit) = CreateFileTools();

            await write.ExecuteAsync(Args(new { file_path = path, content = "line1\n" }), Ctx());
            var appendResult = await write.ExecuteAsync(
                Args(new { file_path = path, content = "line2", append = true }), Ctx());
            Assert.False(appendResult.IsError, TextOf(appendResult));

            // append 后 readState 是磁盘全文（读回），编辑追加段成功且原段保留
            var editResult = await edit.ExecuteAsync(
                Args(new { file_path = path, old_string = "line2", new_string = "line2!" }), Ctx());
            Assert.False(editResult.IsError, TextOf(editResult));

            var content = await File.ReadAllTextAsync(path);
            Assert.Contains("line1", content);
            Assert.Contains("line2!", content);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---------- 行为级：并行批次同文件两 edit 串行、两改动共存 ----------

    [Fact]
    public async Task ParallelExecutor_SameFileEdits_Serialize_BothChangesSurvive()
    {
        var path = Path.Combine(Path.GetTempPath(), $"insighta-bucket-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, "AAA BBB CCC");

        try
        {
            var registry = new ToolRegistry();
            var fileSystem = new LocalFileSystem();
            var validator = new LocalPathValidator();
            var readState = new FileReadState();
            var gate = new FileMutationGate();
            registry.Register(new FileEditTool(fileSystem, validator, readState, gate));

            // 预置读取状态（edit 的 freshness 依赖 read 记录；模拟真实 read→edit 流程）
            var initialInfo = new FileInfo(path);
            readState.RecordRead(path, "AAA BBB CCC", initialInfo.LastWriteTimeUtc);

            var services = new ServiceCollection().AddSingleton(registry).BuildServiceProvider();
            var executor = new ToolCallExecutor(
                "agent", "session",
                (request, _) =>
                {
                    var result = registry.ExecuteAsync(
                        request.ToolCall,
                        new ToolExecutionContext { AgentId = "agent", ToolCallId = request.ToolCall.Id })
                        .GetAwaiter().GetResult();
                    return Task.FromResult(new ToolCallResponse(true, result));
                },
                services, enableInterception: false);

            // 两个 edit 同文件：都基于 readState 缓存（AAA BBB CCC）做替换。真并发下
            // 第二个会因文件 mtime 变化被 freshness 拒绝（modified_since_read）或覆盖
            // 第一个改动；分桶串行后两个改动都必须存活。
            var toolCalls = new[]
            {
                Call("edit_file", new { file_path = path, old_string = "AAA", new_string = "XXX" }, "e1"),
                Call("edit_file", new { file_path = path, old_string = "BBB", new_string = "YYY" }, "e2"),
            };

            await foreach (var _ in executor.ExecuteToolsParallelAsync(toolCalls, CancellationToken.None))
            {
            }

            var results = executor.Results.ToDictionary(r => r.ToolCall.Id);
            Assert.False(results["e1"].Result.IsError, TextOf(results["e1"].Result));
            Assert.False(results["e2"].Result.IsError, TextOf(results["e2"].Result));

            var content = await File.ReadAllTextAsync(path);
            Assert.Contains("XXX", content);
            Assert.Contains("YYY", content);
            Assert.Contains("CCC", content);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
