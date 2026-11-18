using System.Security.Cryptography;
using System.Text;

namespace InsightaAI.Agent.Storage;

/// <summary>
/// 跨进程文件互斥。
/// <para>
/// 命名 Mutex 按目标文件路径区分，同机上多个 Insighta 实例对同一存储文件的写入被串行化。
/// Windows Mutex 具线程亲和性（等待与释放必须在同一线程），因此操作固定在工作线程上同步执行。
/// </para>
/// </summary>
internal sealed class FileMutex
{
    private static readonly TimeSpan AcquireTimeout = TimeSpan.FromSeconds(30);

    private readonly Mutex _mutex;
    private readonly string _targetPath;

    public FileMutex(string targetPath)
    {
        _targetPath = Path.GetFullPath(targetPath);
        var normalized = _targetPath.ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
        _mutex = new Mutex(false, $"InsightaAI.Storage.{hash}");
    }

    /// <summary>
    /// 在互斥锁内执行操作。注意：不要在已持有锁的操作内部再次调用（Mutex 跨线程不可重入）。
    /// </summary>
    public Task RunAsync(Action action) => RunAsync(() =>
    {
        action();
        return true;
    });

    /// <summary>
    /// 在互斥锁内执行操作并返回结果。注意：不要在已持有锁的操作内部再次调用（Mutex 跨线程不可重入）。
    /// </summary>
    public Task<T> RunAsync<T>(Func<T> action)
    {
        return Task.Run(() =>
        {
            var acquired = false;
            try
            {
                acquired = _mutex.WaitOne(AcquireTimeout);
            }
            catch (AbandonedMutexException)
            {
                // 前一持有进程异常退出；当前线程已获得所有权，继续执行
                acquired = true;
            }

            if (!acquired)
                throw new IOException($"获取文件锁超时（{AcquireTimeout.TotalSeconds:0} 秒）：{_targetPath}");

            try
            {
                return action();
            }
            finally
            {
                _mutex.ReleaseMutex();
            }
        });
    }
}

/// <summary>
/// 文件 IO 重试：兜住杀毒软件、资源管理器等外部进程造成的短暂共享冲突。
/// 仅应包单个文件原语操作（读/追加/原子重写），不应包复合操作，避免重试造成重复写入。
/// </summary>
internal static class FileIoRetry
{
    private const int MaxAttempts = 5;

    public static void Run(Action action) => Run(() =>
    {
        action();
        return true;
    });

    public static T Run<T>(Func<T> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            // UnauthorizedAccessException 不是 IOException 子类：File.Move(REPLACE_EXISTING)
            // 遇目标被外部进程（杀软/索引器）以不含 FileShare.Delete 的句柄持有时报
            // ACCESS_DENIED，与 IOException 共享冲突同属瞬时冲突，同样重试。
            catch (Exception ex) when (attempt < MaxAttempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(25 * Math.Pow(2, attempt - 1)));
            }
        }
    }
}
