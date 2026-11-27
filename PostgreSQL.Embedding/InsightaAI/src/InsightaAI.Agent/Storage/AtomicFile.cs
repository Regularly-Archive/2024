using System.Buffers;
using System.Text;
using System.Text.Json;

namespace InsightaAI.Agent.Storage;

/// <summary>
/// 统一的原子文件替换与安全读取原语（#47/#35 收口）。
/// 所有"单文件状态"的落盘（todo、permission、session 索引、memory metadata、MEMORY.md 等）
/// 都应经由这里，不要再手搓 tmp + Move——历史上同一模式被重复实现了三次，
/// 且各自漏掉了不同的加固点（BOM 剥离、UnauthorizedAccessException 重试、finally 清理）。
/// </summary>
public static class AtomicFile
{
    /// <summary>
    /// 读取全量字节：文件缺失返回 null；UTF-8 BOM（EF BB BF）自动剥离。
    /// BOM 会让 System.Text.Json 在首个 token 处失败，静默回落"从未写过"类语义（#35 教训）。
    /// </summary>
    public static byte[]? ReadAllBytesSafe(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            bytes = bytes[3..];
        }

        return bytes;
    }

    /// <summary>
    /// 原子替换：write 写入临时文件 → FileIoRetry 包裹的 Move(REPLACE_EXISTING) → finally 清理临时文件。
    /// 重试覆盖 IOException 与 UnauthorizedAccessException（FileShare.Read 读者阻塞 replace 时
    /// Windows 报 ACCESS_DENIED 而非共享冲突，FileIoRetry 注释有完整分析）。
    /// <paramref name="retry"/> 供外层已有重试策略的调用方关闭，避免嵌套放大（5×5 次尝试）。
    /// </summary>
    public static void Replace(string path, Action<Stream> write, bool retry = true)
    {
        var tempFile = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(tempFile))
            {
                write(stream);
            }

            var move = (Action)(() => File.Move(tempFile, path, overwrite: true));
            if (retry)
            {
                FileIoRetry.Run(() =>
                {
                    move();
                    return true;
                });
            }
            else
            {
                move();
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 清理失败无害（留 tmp 即可），不得吞掉 Move 的原始异常
            }
        }
    }

    /// <inheritdoc cref="Replace(string, Action{Stream}, bool)"/>
    public static async Task ReplaceAsync(string path, Func<Stream, Task> write, bool retry = true, CancellationToken cancellationToken = default)
    {
        var tempFile = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Create(tempFile))
            {
                await write(stream);
            }

            void Move() => File.Move(tempFile, path, overwrite: true);

            if (retry)
            {
                await Task.Run(() => FileIoRetry.Run(() =>
                {
                    Move();
                    return true;
                }), cancellationToken);
            }
            else
            {
                Move();
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 清理失败无害（留 tmp 即可），不得吞掉 Move 的原始异常
            }
        }
    }

    /// <summary>原子替换整个文本文件（UTF-8 无 BOM）。</summary>
    public static Task ReplaceTextAsync(string path, string content, bool retry = true, CancellationToken cancellationToken = default)
        => ReplaceAsync(path, async stream =>
        {
            await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);
            await writer.WriteAsync(content.AsMemory(), cancellationToken);
            await writer.FlushAsync(cancellationToken);
        }, retry, cancellationToken);
}

/// <summary>
/// 单文件 JSON 状态的 best-effort 读写糖衣，构建在 <see cref="AtomicFile"/> 之上。
/// 语义：缺失/损坏 → 返回 default（调用方决定业务默认值——"从未写过"、"未授权"等）；
/// 写入经原子替换 + 瞬时冲突重试。DTO 自身的 <c>[JsonRequired]</c> 等特性继续生效
/// （缺属性反序列化抛 JsonException → 归入损坏）。
/// </summary>
public static class JsonStateFile
{
    /// <summary>JSON 读失败（缺失/损坏/瞬时 IO 冲突耗尽）一律返回 default；BOM 由 ReadAllBytesSafe 统一剥离。</summary>
    public static async Task<T?> TryReadAsync<T>(string path, JsonSerializerOptions? options = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var bytes = AtomicFile.ReadAllBytesSafe(path);
            if (bytes is null || bytes.Length == 0)
            {
                return default;
            }

            await using var stream = new MemoryStream(bytes);
            return await JsonSerializer.DeserializeAsync<T>(stream, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    /// <summary>JSON 原子写入；Move 瞬时冲突由 <see cref="AtomicFile"/> 内的重试兜底。</summary>
    public static Task WriteAsync<T>(string path, T value, JsonSerializerOptions? options = null, CancellationToken cancellationToken = default)
        => AtomicFile.ReplaceAsync(path, async stream =>
        {
            await JsonSerializer.SerializeAsync(stream, value, options, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }, retry: true, cancellationToken);
}
