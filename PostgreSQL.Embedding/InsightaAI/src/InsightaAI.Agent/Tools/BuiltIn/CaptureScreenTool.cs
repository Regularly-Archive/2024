using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Vision;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace InsightaAI.Agent.Tools.BuiltIn;

/// <summary>
/// capture_screen 工具 - 捕获主显示器为 PNG 文件，并默认用视觉模型分析。
/// 薄壳：参数解析 + 错误转换，截图委托给 <see cref="IScreenCaptureService"/>，分析委托给 <see cref="IVisionService"/>。
/// 隐私边界：截图文件可能随 analyze 发送给视觉模型——工具 Description 已声明，交互会话的权限确认由宿主 TerminalToolPermissionHook 承担。
/// </summary>
public class CaptureScreenTool : ITool
{
    public string Name => "capture_screen";

    public ToolDefinition Definition { get; }

    public CaptureScreenTool()
    {
        Definition = new ToolDefinition
        {
            Name = Name,
            Description = "Capture the primary display to a PNG file, optionally analyzing it with the vision model. " +
                "Use when you need to see the user's screen (UI state, error dialogs, rendering results). " +
                "Note: the captured image may be sent to the vision model for analysis. " +
                "Requires a graphical desktop session; fails cleanly on headless environments.",
            Schema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    analyze = new
                    {
                        type = "boolean",
                        description = "Analyze the screenshot with the vision model immediately after capture. Default true."
                    },
                    prompt = new
                    {
                        type = "string",
                        description = "Optional instruction for the vision model (only used when analyze is true). " +
                            "Defaults to a detailed Chinese description."
                    },
                    output = new
                    {
                        type = "string",
                        description = "Optional save path for the PNG. Defaults to a timestamped file in the temp directory."
                    }
                }
            })
        };
    }

    public async Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context)
    {
        var outputPath = args.TryGetValue("output", out var o) ? AsString(o) : null;
        if (string.IsNullOrWhiteSpace(outputPath))
            outputPath = Path.Combine(Path.GetTempPath(), $"insighta-capture-{DateTime.Now:yyyyMMdd_HHmmss}.png");

        var analyze = !args.TryGetValue("analyze", out var a) || (AsBool(a) ?? true);
        var prompt = args.TryGetValue("prompt", out var p) ? AsString(p) : null;

        IScreenCaptureService? capture;
        try
        {
            capture = context.Services?.GetService<IScreenCaptureService>();
        }
        catch (InvalidOperationException)
        {
            // 服务已登记但依赖缺失，视作不可用（与 VisionTool 同策略）
            capture = null;
        }

        if (capture is null)
        {
            return ToolResult.FromError(
                "Screen capture is not available in this environment. " +
                "The host did not register a screen capture service (unsupported platform or headless host).");
        }

        ScreenCaptureResult shot;
        try
        {
            shot = await capture.CaptureAsync(outputPath, context.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.FromError($"Screen capture failed unexpectedly: {ex.Message}");
        }

        if (!shot.Success)
            return ToolResult.FromError(shot.Error ?? "Screen capture failed.");

        var footer = $"[Screenshot: {shot.FilePath}{FormatSize(shot.Width, shot.Height)}, {new FileInfo(shot.FilePath!).Length / 1024.0:F0} KB, backend: {shot.Backend}]";

        if (!analyze)
        {
            return ToolResult.FromText(
                "Screenshot saved.\n" + footer + "\n" +
                "Use read_image with this path if you need to analyze the content.");
        }

        IVisionService? vision;
        try
        {
            vision = context.Services?.GetService<IVisionService>();
        }
        catch (InvalidOperationException)
        {
            vision = null;
        }

        if (vision is null)
        {
            // 截图本身成功，只是没有视觉模型可用——不算错误。
            return ToolResult.FromText(
                "Screenshot saved, but visual analysis is unavailable: no vision model is configured " +
                "(configure one via 'config vision-model').\n" + footer);
        }

        try
        {
            var description = await vision.AnalyzeAsync(
                shot.FilePath!,
                string.IsNullOrWhiteSpace(prompt) ? "请用中文尽可能详细地描述这张屏幕截图。" : prompt!,
                context.CancellationToken);

            if (string.IsNullOrWhiteSpace(description))
            {
                // 描述为空时降级为"截图成功 + 路径"，避免整次调用报错。
                return ToolResult.FromText(
                    "Screenshot saved, but the vision model returned an empty description.\n" + footer);
            }

            return ToolResult.FromText(description.TrimEnd() + "\n\n" + footer);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 分析失败不影响截图产物交付。
            return ToolResult.FromText($"Screenshot saved, but visual analysis failed: {ex.Message}\n" + footer);
        }
    }

    // ---------------------------------------------------------------- Helpers

    /// <summary>参数值转字符串，兼容 JsonElement 与原生类型。</summary>
    private static string? AsString(object? value) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement e => e.ToString(),
        _ => value.ToString()
    };

    /// <summary>参数值转 bool，兼容 JsonElement 与原生类型；无法解析返回 null。</summary>
    private static bool? AsBool(object? value) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        JsonElement { ValueKind: JsonValueKind.String } e => bool.TryParse(e.GetString(), out var b) ? b : null,
        bool b => b,
        _ => bool.TryParse(value.ToString(), out var b2) ? b2 : null
    };

    /// <summary>尺寸段（带前导逗号空格），如 ", 2560x1440"；未知时为空串。</summary>
    private static string FormatSize(int? width, int? height) =>
        width is int w && height is int h ? $", {w}x{h}" : "";
}
