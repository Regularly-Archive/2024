using System.Collections.Concurrent;

namespace InsightaAI.Agent.Tools;

/// <summary>
/// 同进程内文件变更串行化闸门（tool-args-and-file-serialization-design.md §2 问题 B 层 2）：
/// per-agent 的 keyed SemaphoreSlim。执行器层分桶（ToolCallExecutor.BucketByFile）从
/// 计划层消除同批同文件竞态；本闸门兜底分桶覆盖不到的窗口——跨轮 write→edit 缓存过期、
/// bash 隐式写文件之后的 mtime 竞态等。edit_file / write_file / read_file 三工具进锁域，
/// 锁键统一走 FileReadState.NormalizeKey（GetFullPath + OrdinalIgnoreCase 语义一致）。
/// </summary>
/// <remarks>
/// 无嵌套加锁路径：每个工具调用至多持有一把键锁，且工具间不互相调用——无死锁环。
/// GetOrAdd 创建的 SemaphoreSlim 随 Agent 生命周期存续，不显式 Dispose（跨调用复用，
/// 释放 Semaphore 本体会破坏后续等待者）。
/// </remarks>
public sealed class FileMutationGate
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 进入指定规范化路径的锁域。acquire 完成在 try 之外（WaitAsync 被取消时抛
    /// OperationCanceledException 且未持有信号量，调用方不得进入 finally Release），
    /// 成功后返回 IDisposable；using 声明式释放。
    /// </summary>
    public async Task<IDisposable> EnterAsync(string normalizedKey, CancellationToken cancellationToken = default)
    {
        var gate = _gates.GetOrAdd(normalizedKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
