using System.Buffers.Binary;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Vision;

namespace InsightaAI.Agent.Tests.Vision;

public sealed class ScreenCaptureServiceTests
{
    // ------------------------------------------------------------------ fakes

    private sealed class FakeShellExecutor : IShellExecutor
    {
        public List<string> Commands { get; } = new();

        private readonly Queue<ShellResult> _results = new();

        public FakeShellExecutor(params ShellResult[] results)
        {
            foreach (var r in results) _results.Enqueue(r);
        }

        public Task<ShellResult> ExecuteAsync(
            string command,
            string? workingDirectory = null,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult(_results.Count > 0 ? _results.Dequeue() : new ShellResult { ExitCode = 0 });
        }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>构造最小 PNG 头（签名 + IHDR 宽高），足够 TryReadPngSize 解析。</summary>
    private static byte[] PngHeader(int width, int height)
    {
        var bytes = new byte[24];
        bytes[0] = 0x89;
        bytes[1] = (byte)'P';
        bytes[2] = (byte)'N';
        bytes[3] = (byte)'G';
        bytes[4] = 0x0D; // IHDR 数据长度 13 的高字节
        bytes[12] = (byte)'I';
        bytes[13] = (byte)'H';
        bytes[14] = (byte)'D';
        bytes[15] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), height);
        return bytes;
    }

    private static string CreateTempPng(int width = 2560, int height = 1440)
    {
        var path = Path.Combine(Path.GetTempPath(), $"insighta-capture-test-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, PngHeader(width, height));
        return path;
    }

    private static Func<string, string?> EnvWith(string name, string value) =>
        key => key == name ? value : null;

    // ------------------------------------------------------------------ Windows 模板

    /// <summary>
    /// V0 实弹验证的核心产出：SetProcessDPIAware 必须先于 WinForms 加载。
    /// 顺序颠倒会静默产出 DPI 虚拟化后的逻辑分辨率截图（150% 缩放下丢失 44% 像素，无任何报错）。
    /// </summary>
    [Fact]
    public void BuildWindowsScript_DpiAwareCallPrecedesWinFormsLoad()
    {
        var script = ScreenCaptureService.BuildWindowsScript(@"C:\temp\shot.png");

        var dpiAwareIndex = script.IndexOf("[DpiEarly]::SetProcessDPIAware()", StringComparison.Ordinal);
        var winFormsIndex = script.IndexOf("Add-Type -AssemblyName System.Windows.Forms", StringComparison.Ordinal);

        Assert.True(dpiAwareIndex >= 0, "script must call SetProcessDPIAware");
        Assert.True(winFormsIndex >= 0, "script must load System.Windows.Forms");
        Assert.True(dpiAwareIndex < winFormsIndex, "SetProcessDPIAware must come BEFORE WinForms/GDI load (V0 finding)");
    }

    [Fact]
    public void BuildWindowsScript_UsesPrimaryScreenAndEmbedsPath()
    {
        var script = ScreenCaptureService.BuildWindowsScript(@"C:\temp\shot.png");

        Assert.Contains("PrimaryScreen.Bounds", script); // 主屏语义
        Assert.Contains("CopyFromScreen", script);
        Assert.Contains(@"'C:\temp\shot.png'", script); // 路径已嵌入
    }

    [Fact]
    public async Task CaptureAsync_Windows_Success_ParsesSizeFromPng()
    {
        var path = CreateTempPng(width: 2560, height: 1440);
        try
        {
            var shell = new FakeShellExecutor(new ShellResult { ExitCode = 0 });
            var service = new ScreenCaptureService(shell, platformOverride: "windows");

            var result = await service.CaptureAsync(path);

            Assert.True(result.Success);
            Assert.Equal("windows-gdi", result.Backend);
            Assert.Equal(2560, result.Width);
            Assert.Equal(1440, result.Height);
            Assert.Equal(path, result.FilePath);
            Assert.Equal(ScreenCaptureService.BuildWindowsScript(path), shell.Commands.Single());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CaptureAsync_Windows_NoFileProduced_ReportsError()
    {
        // FakeShell 不真正执行命令，因此输出文件不会存在
        var path = Path.Combine(Path.GetTempPath(), $"insighta-capture-test-{Guid.NewGuid():N}.png");
        var shell = new FakeShellExecutor(new ShellResult { ExitCode = 0 });
        var service = new ScreenCaptureService(shell, platformOverride: "windows");

        var result = await service.CaptureAsync(path);

        Assert.False(result.Success);
        Assert.Contains("no PNG file", result.Error);
    }

    // ------------------------------------------------------------------ macOS

    [Fact]
    public async Task CaptureAsync_Macos_MissingFile_PromptsTccPermission()
    {
        var path = Path.Combine(Path.GetTempPath(), $"insighta-capture-test-{Guid.NewGuid():N}.png");
        var shell = new FakeShellExecutor(new ShellResult { ExitCode = 0 }); // TCC 未授权时的静默失败形态
        var service = new ScreenCaptureService(shell, platformOverride: "macos");

        var result = await service.CaptureAsync(path);

        Assert.False(result.Success);
        Assert.Contains("Screen Recording", result.Error);
        Assert.Contains("screencapture -D 1 -x", shell.Commands.Single()); // 主屏语义
    }

    // ------------------------------------------------------------------ Linux

    [Fact]
    public async Task CaptureAsync_Linux_Headless_FailsFastWithoutProbing()
    {
        var shell = new FakeShellExecutor();
        var service = new ScreenCaptureService(
            shell,
            environmentReader: _ => null,
            platformOverride: "linux");

        var result = await service.CaptureAsync("/tmp/shot.png");

        Assert.False(result.Success);
        Assert.Contains("No graphical session", result.Error);
        Assert.Empty(shell.Commands); // 未进入探测链
    }

    [Fact]
    public async Task CaptureAsync_Linux_ProbesChainAndUsesFirstAvailable()
    {
        var path = CreateTempPng(width: 1920, height: 1080);
        try
        {
            // 探测输出：grim 可用（探测命令本身返回 exit 0，输出内容模拟探测结果）
            var shell = new FakeShellExecutor(new ShellResult { ExitCode = 0, Stdout = "grim\n" });
            var service = new ScreenCaptureService(
                shell,
                environmentReader: EnvWith("WAYLAND_DISPLAY", "wayland-0"),
                platformOverride: "linux");

            var result = await service.CaptureAsync(path);

            Assert.True(result.Success);
            Assert.Equal("grim", result.Backend);
            Assert.Equal(2, shell.Commands.Count);
            Assert.StartsWith("for c in grim", shell.Commands[0]); // 探测命令
            Assert.Equal($"grim '{path}'", shell.Commands[1]); // grim 优先
            Assert.Equal(1920, result.Width);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CaptureAsync_Linux_FirstBackendFails_FallsBackToNext()
    {
        var path = CreateTempPng(width: 1280, height: 720);
        try
        {
            var shell = new FakeShellExecutor(
                new ShellResult { ExitCode = 0, Stdout = "scrot\nmaim\n" }, // probe
                new ShellResult { ExitCode = 1, Stderr = "scrot: no X" },   // scrot 失败
                new ShellResult { ExitCode = 0 });                          // maim 成功（测试已创建文件）
            var service = new ScreenCaptureService(
                shell,
                environmentReader: EnvWith("DISPLAY", ":0"),
                platformOverride: "linux");

            var result = await service.CaptureAsync(path);

            Assert.True(result.Success);
            Assert.Equal("maim", result.Backend);
            Assert.Equal(3, shell.Commands.Count);
            Assert.Equal($"maim '{path}'", shell.Commands[2]);
            Assert.Equal(1280, result.Width);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CaptureAsync_Linux_NoToolsInstalled_ReportsInstallHints()
    {
        var shell = new FakeShellExecutor(new ShellResult { ExitCode = 0, Stdout = "" });
        var service = new ScreenCaptureService(
            shell,
            environmentReader: EnvWith("DISPLAY", ":0"),
            platformOverride: "linux");

        var result = await service.CaptureAsync("/tmp/shot.png");

        Assert.False(result.Success);
        Assert.Contains("Install one of", result.Error);
        Assert.Contains("grim", result.Error);
    }

    [Fact]
    public async Task CaptureAsync_Linux_AllBackendsFail_AggregatesErrors()
    {
        var shell = new FakeShellExecutor(
            new ShellResult { ExitCode = 0, Stdout = "scrot\nmaim\n" },
            new ShellResult { ExitCode = 1, Stderr = "scrot boom" },
            new ShellResult { ExitCode = 0 }); // maim exit 0 但文件不存在 → 视作失败
        var service = new ScreenCaptureService(
            shell,
            environmentReader: EnvWith("DISPLAY", ":0"),
            platformOverride: "linux");

        var missing = Path.Combine(Path.GetTempPath(), $"insighta-capture-test-{Guid.NewGuid():N}.png");
        var result = await service.CaptureAsync(missing);

        Assert.False(result.Success);
        Assert.Contains("All screenshot backends failed", result.Error);
        Assert.Contains("scrot: exit=1", result.Error);
    }

    // ------------------------------------------------------------------ PNG 解析

    [Fact]
    public void TryReadPngSize_ValidHeader_ParsesDimensions()
    {
        var path = CreateTempPng(width: 3840, height: 2160);
        try
        {
            var size = ScreenCaptureService.TryReadPngSize(path);
            Assert.Equal((3840, 2160), size);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TryReadPngSize_NotAPng_ReturnsNull()
    {
        var path = Path.Combine(Path.GetTempPath(), $"insighta-capture-test-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }); // JPEG 魔数
        try
        {
            Assert.Null(ScreenCaptureService.TryReadPngSize(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TryReadPngSize_MissingFile_ReturnsNull()
    {
        Assert.Null(ScreenCaptureService.TryReadPngSize(Path.Combine(Path.GetTempPath(), "insighta-nonexistent.png")));
    }
}
