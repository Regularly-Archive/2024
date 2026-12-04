using InsightaAI.Agent.Common;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using InsightaAI.Agent.Storage;
using Xunit;

namespace InsightaAI.Agent.Tests.Storage;

public class AtomicFileTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "atomicfile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ReadAllBytesSafe_MissingFile_ReturnsNull()
    {
        var root = CreateTempDir();
        try
        {
            Assert.Null(AtomicFile.ReadAllBytesSafe(Path.Combine(root, "nope.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReadAllBytesSafe_StripsUtf8Bom()
    {
        var root = CreateTempDir();
        try
        {
            var path = Path.Combine(root, "bom.json");
            File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("{\"a\":1}")]);

            var bytes = AtomicFile.ReadAllBytesSafe(path);

            Assert.NotNull(bytes);
            Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Replace_HappyPath_ReplacesContent_AndCleansTemp()
    {
        var root = CreateTempDir();
        try
        {
            var path = Path.Combine(root, "state.json");
            File.WriteAllText(path, "old");

            AtomicFile.Replace(path, stream =>
            {
                using var writer = new StreamWriter(stream, leaveOpen: true);
                writer.Write("new");
            });

            Assert.Equal("new", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Replace_WhenDestinationLockedForever_ThrowsAfterRetries()
    {
        var root = CreateTempDir();
        try
        {
            var path = Path.Combine(root, "state.json");
            File.WriteAllText(path, "keep");

            // FileShare.Read 读者永久持有目标：replace 需要 DELETE 权限，必失败
            using var lockStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

            var sw = Stopwatch.StartNew();
            var ex = Assert.ThrowsAny<Exception>(() =>
                AtomicFile.Replace(path, stream =>
                {
                    using var writer = new StreamWriter(stream, leaveOpen: true);
                    writer.Write("x");
                }));
            sw.Stop();

            // FileIoRetry 5 次尝试：退避 25+50+100+200=375ms，耗时下界证明重试发生过
            Assert.True(ex is IOException or UnauthorizedAccessException, $"unexpected {ex.GetType().Name}");
            Assert.True(sw.ElapsedMilliseconds >= 300, $"elapsed={sw.ElapsedMilliseconds}ms, retries missing");
            Assert.Equal("keep", File.ReadAllText(path)); // 失败不破坏旧文件
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReplaceTextAsync_RoundTripsContent()
    {
        var root = CreateTempDir();
        try
        {
            var path = Path.Combine(root, "MEMORY.md");
            const string content = "# 会话记忆\n- 第一行\r\n- 第二行\n";

            await AtomicFile.ReplaceTextAsync(path, content);

            Assert.Equal(content, await File.ReadAllTextAsync(path));
            // UTF-8 无 BOM（与原 WriteAllTextAsync 产物一致）
            var raw = await File.ReadAllBytesAsync(path);
            Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task JsonStateFile_TryRead_MissingOrCorruptOrBom()
    {
        var root = CreateTempDir();
        try
        {
            // 缺失 → default
            Assert.Null(await JsonStateFile.TryReadAsync<Sample>(Path.Combine(root, "missing.json")));

            // 损坏 → default
            var corrupt = Path.Combine(root, "corrupt.json");
            await File.WriteAllTextAsync(corrupt, "{ not json");
            Assert.Null(await JsonStateFile.TryReadAsync<Sample>(corrupt));

            // BOM + 合法 JSON → 正常解析（#35 教训：BOM 不得静默回落）
            var bom = Path.Combine(root, "bom.json");
            File.WriteAllBytes(bom, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("""{"Name":"x","Value":3}""")]);

            var loaded = await JsonStateFile.TryReadAsync<Sample>(bom);
            Assert.NotNull(loaded);
            Assert.Equal("x", loaded!.Name);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task JsonStateFile_WriteRead_RoundTrip()
    {
        var root = CreateTempDir();
        try
        {
            var path = Path.Combine(root, "state.json");
            await JsonStateFile.WriteAsync(path, new Sample("hello", 42));

            var loaded = await JsonStateFile.TryReadAsync<Sample>(path);
            Assert.NotNull(loaded);
            Assert.Equal("hello", loaded!.Name);
            Assert.Equal(42, loaded.Value);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed record Sample(string? Name = null, int Value = 0);
}
