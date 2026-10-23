using System.Buffers.Binary;
using System.Runtime.InteropServices;
using InsightaAI.Agent.Abstractions;

namespace InsightaAI.Agent.Vision;

/// <summary>
/// 截图服务：按运行平台选择系统自带命令（外部工具编排），PNG 编码由外部工具完成，
/// .NET 侧零新增图像依赖。截图是短命命令，服务内套 15s 超时，不消耗 Shell 的 120s 全额预算。
/// </summary>
public sealed class ScreenCaptureService : IScreenCaptureService
{
    /// <summary>单次截图命令超时。</summary>
    internal static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(15);

    private readonly IShellExecutor _shell;

    /// <summary>环境变量读取器（测试注入用；默认读取进程环境）。</summary>
    private readonly Func<string, string?> _environment;

    /// <summary>平台覆盖（测试注入用：windows / macos / linux；null 按运行时判定）。</summary>
    private readonly string? _platformOverride;

    public ScreenCaptureService(
        IShellExecutor shellExecutor,
        Func<string, string?>? environmentReader = null,
        string? platformOverride = null)
    {
        _shell = shellExecutor ?? throw new ArgumentNullException(nameof(shellExecutor));
        _environment = environmentReader ?? Environment.GetEnvironmentVariable;
        _platformOverride = platformOverride;
    }

    /// <inheritdoc />
    public async Task<ScreenCaptureResult> CaptureAsync(string outputPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(CaptureTimeout);

        try
        {
            var platform = _platformOverride ?? ClassifyPlatform();
            return platform switch
            {
                "windows" => await CaptureWindowsAsync(outputPath, timeoutCts.Token),
                "macos" => await CaptureMacOSAsync(outputPath, timeoutCts.Token),
                "linux" => await CaptureLinuxAsync(outputPath, timeoutCts.Token),
                _ => ScreenCaptureResult.Fail($"Screen capture is not supported on this platform: {RuntimeInformation.OSDescription}.")
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ScreenCaptureResult.Fail($"Screen capture timed out after {CaptureTimeout.TotalSeconds:N0}s.");
        }
    }

    private static string ClassifyPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "windows";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "macos";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return "linux";
        return "unknown";
    }

    // ---------------------------------------------------------------- Windows

    /// <summary>
    /// 构建 Windows 截图脚本（PowerShell）。
    /// ⚠️ 顺序硬约束（V0 实弹验证 2026-10-22）：SetProcessDPIAware 的 P/Invoke 调用必须先于
    /// 加载 System.Windows.Forms / System.Drawing。WinForms/GDI 初始化后再调用会静默无效
    /// （返回 True 但 Bounds 仍是 DPI 虚拟化后的逻辑坐标，150% 缩放下丢失 44% 像素且无任何报错）。
    /// 本方法被单测锁定语句顺序，勿调整。
    /// </summary>
    public static string BuildWindowsScript(string outputPath)
    {
        var path = QuotePowerShell(outputPath);
        return string.Join("; ",
            "Add-Type -TypeDefinition 'using System.Runtime.InteropServices; public class DpiEarly { [DllImport(\"user32.dll\")] public static extern bool SetProcessDPIAware(); }'",
            "[DpiEarly]::SetProcessDPIAware() | Out-Null",
            "Add-Type -AssemblyName System.Windows.Forms,System.Drawing",
            "$b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds",
            "$bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)",
            "$g = [System.Drawing.Graphics]::FromImage($bmp)",
            "$g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)",
            $"$bmp.Save({path}, [System.Drawing.Imaging.ImageFormat]::Png)",
            "$g.Dispose(); $bmp.Dispose()");
    }

    private async Task<ScreenCaptureResult> CaptureWindowsAsync(string outputPath, CancellationToken ct)
    {
        var result = await _shell.ExecuteAsync(BuildWindowsScript(outputPath), null, ct);

        if (!result.Success)
            return ScreenCaptureResult.Fail($"Windows screen capture failed (exit {result.ExitCode}): {Truncate(result.Stderr)}");

        if (!IsValidOutput(outputPath))
            return ScreenCaptureResult.Fail("Windows screen capture exited successfully but no PNG file was produced.");

        var size = TryReadPngSize(outputPath);
        return ScreenCaptureResult.Ok(outputPath, size?.Width, size?.Height, "windows-gdi");
    }

    // ---------------------------------------------------------------- macOS

    private async Task<ScreenCaptureResult> CaptureMacOSAsync(string outputPath, CancellationToken ct)
    {
        // -D 1 锁定主显示器；-x 静音。
        var command = $"screencapture -D 1 -x {QuotePosix(outputPath)}";
        var result = await _shell.ExecuteAsync(command, null, ct);

        if (!IsValidOutput(outputPath))
        {
            // macOS TCC 陷阱：部分版本未授权时 exit 0 但产物缺失/只有壁纸，无法程序化检测内容正确性。
            return ScreenCaptureResult.Fail(
                "macOS screen capture produced no file. This usually means the Screen Recording permission " +
                "(System Settings → Privacy & Security → Screen Recording) has not been granted to the terminal " +
                "running Insighta. Grant it, then retry." +
                (result.Success ? "" : $" (screencapture exit {result.ExitCode}: {Truncate(result.Stderr)})"));
        }

        var size = TryReadPngSize(outputPath);
        return ScreenCaptureResult.Ok(outputPath, size?.Width, size?.Height, "screencapture");
    }

    // ---------------------------------------------------------------- Linux

    /// <summary>Linux 截图后端探测链（按优先级排序）。Wayland 原生工具优先，X11 工具兜底。</summary>
    internal static readonly IReadOnlyList<string> LinuxBackendChain =
    [
        "grim", "gnome-screenshot", "spectacle", "scrot", "maim", "import"
    ];

    /// <summary>构建 Linux 后端对应的截图命令（路径已 POSIX 引用）。</summary>
    internal static string? BuildLinuxCommand(string backend, string outputPath)
    {
        var path = QuotePosix(outputPath);
        return backend switch
        {
            "grim" => $"grim {path}",
            "gnome-screenshot" => $"gnome-screenshot -f {path}",
            "spectacle" => $"spectacle -b -n -o {path}",
            "scrot" => $"scrot -o {path}",
            "maim" => $"maim {path}",
            "import" => $"import -window root {path}",
            _ => null
        };
    }

    private async Task<ScreenCaptureResult> CaptureLinuxAsync(string outputPath, CancellationToken ct)
    {
        // Headless 快速失败：无图形会话时不进探测链，避免超时后才报错。
        var display = _environment("DISPLAY");
        var wayland = _environment("WAYLAND_DISPLAY");
        if (string.IsNullOrEmpty(display) && string.IsNullOrEmpty(wayland))
        {
            return ScreenCaptureResult.Fail(
                "No graphical session detected (DISPLAY and WAYLAND_DISPLAY are both unset). " +
                "Screen capture requires a desktop session; this environment appears to be headless (e.g. SSH without X forwarding).");
        }

        // 一次探测全部候选，输出按链优先级排序的可用命令列表。
        // 命令刻意避开 \n 与双引号，绕开 LocalShellExecutor 的转义链。
        var probe = "for c in " + string.Join(" ", LinuxBackendChain) +
                    "; do command -v $c >/dev/null 2>&1 && echo $c; done";
        var probeResult = await _shell.ExecuteAsync(probe, null, ct);

        var candidates = probeResult.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (candidates.Length == 0)
        {
            return ScreenCaptureResult.Fail(
                "No screenshot tool found on this system. Install one of: " +
                "grim (Wayland), gnome-screenshot, spectacle, scrot, maim, or ImageMagick (import).");
        }

        // 逐个尝试，一个失败继续下一个（探测到 ≠ 能跑：如装了 grim 但无 wlroots 合成器）。
        var failures = new List<string>();
        foreach (var backend in candidates)
        {
            var command = BuildLinuxCommand(backend, outputPath);
            if (command is null) continue;

            var result = await _shell.ExecuteAsync(command, null, ct);
            if (result.Success && IsValidOutput(outputPath))
            {
                var size = TryReadPngSize(outputPath);
                return ScreenCaptureResult.Ok(outputPath, size?.Width, size?.Height, backend);
            }

            failures.Add($"{backend}: exit={result.ExitCode}" +
                         (string.IsNullOrEmpty(result.Stderr) ? "" : $" {Truncate(result.Stderr)}"));
        }

        return ScreenCaptureResult.Fail(
            "All screenshot backends failed. " + string.Join("; ", failures));
    }

    // ---------------------------------------------------------------- Helpers

    private static bool IsValidOutput(string path) =>
        File.Exists(path) && new FileInfo(path).Length > 0;

    /// <summary>解析 PNG IHDR 尺寸（偏移 16–23，大端），不加载任何图像库。失败返回 null。</summary>
    public static (int Width, int Height)? TryReadPngSize(string filePath)
    {
        try
        {
            Span<byte> header = stackalloc byte[24];
            using var fs = File.OpenRead(filePath);
            var read = 0;
            while (read < header.Length)
            {
                var n = fs.Read(header[read..]);
                if (n == 0) return null;
                read += n;
            }

            if (header[0] != 0x89 || header[1] != (byte)'P' || header[2] != (byte)'N' || header[3] != (byte)'G')
                return null;

            var width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
            var height = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
            return width > 0 && height > 0 ? (width, height) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>PowerShell 单引号字符串转义（' → ''）。</summary>
    private static string QuotePowerShell(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>POSIX shell 单引号转义（' → '\''）。</summary>
    private static string QuotePosix(string s) => "'" + s.Replace("'", "'\\''") + "'";

    private static string Truncate(string s, int maxLength = 300) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= maxLength ? s : s[..maxLength] + "…");
}
