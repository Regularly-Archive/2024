namespace InsightaAI.Agent.Vision;

/// <summary>
/// 截图结果。
/// </summary>
public sealed record ScreenCaptureResult
{
    /// <summary>是否成功产生截图文件。</summary>
    public bool Success { get; init; }

    /// <summary>截图文件路径（成功时非空）。</summary>
    public string? FilePath { get; init; }

    /// <summary>图片宽度（像素），无法解析时为 null。</summary>
    public int? Width { get; init; }

    /// <summary>图片高度（像素），无法解析时为 null。</summary>
    public int? Height { get; init; }

    /// <summary>实际使用的截图后端（如 "windows-gdi" / "screencapture" / "grim"）。</summary>
    public string? Backend { get; init; }

    /// <summary>失败原因（含平台指引文案）。</summary>
    public string? Error { get; init; }

    public static ScreenCaptureResult Ok(string filePath, int? width, int? height, string backend) => new()
    {
        Success = true,
        FilePath = filePath,
        Width = width,
        Height = height,
        Backend = backend
    };

    public static ScreenCaptureResult Fail(string error) => new() { Success = false, Error = error };
}

/// <summary>
/// 屏幕截图服务契约：将主显示器内容捕获为 PNG 文件。
/// 实现采用"外部工具编排 + 能力探测"（各平台系统自带命令），核心库零原生截图依赖；
/// 语义统一为"主显示器"（Windows PrimaryScreen / macOS -D 1 / Linux 尽力而为，视探测到的工具默认行为而定）。
/// </summary>
public interface IScreenCaptureService
{
    Task<ScreenCaptureResult> CaptureAsync(string outputPath, CancellationToken cancellationToken = default);
}
