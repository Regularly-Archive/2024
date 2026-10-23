using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Tools.BuiltIn;
using InsightaAI.Agent.Vision;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using System.Buffers.Binary;
using System.Text.Json;

namespace InsightaAI.Agent.Tests.Tools;

public sealed class CaptureScreenToolTests
{
    // ------------------------------------------------------------------ fakes

    /// <summary>模拟截图服务：成功时在输出路径写入真实 PNG 头（工具层 footer 会读文件大小）。</summary>
    private sealed class FakeCaptureService : IScreenCaptureService
    {
        public ScreenCaptureResult NextResult { get; set; } = new() { Success = false, Error = "not configured" };

        public string? RequestedPath { get; private set; }

        public Task<ScreenCaptureResult> CaptureAsync(string outputPath, CancellationToken cancellationToken = default)
        {
            RequestedPath = outputPath;

            if (NextResult.Success)
            {
                // 模拟截图产物：工具层会用 FileInfo.Length 渲染 footer
                File.WriteAllBytes(outputPath, PngHeader(2560, 1440));
                return Task.FromResult(NextResult with { FilePath = outputPath });
            }

            return Task.FromResult(NextResult);
        }
    }

    private sealed class FakeVisionService : IVisionService
    {
        public string? Source { get; private set; }

        public string? Prompt { get; private set; }

        public string Description { get; set; } = "a desktop with an editor open";

        public Task<string> AnalyzeAsync(string source, string prompt, CancellationToken cancellationToken = default)
        {
            Source = source;
            Prompt = prompt;
            return Task.FromResult(Description);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static byte[] PngHeader(int width, int height)
    {
        var bytes = new byte[24];
        bytes[0] = 0x89;
        bytes[1] = (byte)'P';
        bytes[2] = (byte)'N';
        bytes[3] = (byte)'G';
        bytes[4] = 0x0D;
        bytes[12] = (byte)'I';
        bytes[13] = (byte)'H';
        bytes[14] = (byte)'D';
        bytes[15] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), height);
        return bytes;
    }

    private static ToolExecutionContext CreateContext(IServiceProvider? services = null) =>
        new() { AgentId = "agent", ToolCallId = "call-1", Services = services };

    private static string GetText(ToolResult result) =>
        Assert.IsType<TextBlock>(Assert.Single(result.Content)).Text;

    private static (CaptureScreenTool Tool, FakeCaptureService Capture, ServiceProvider Services) Setup(
        Action<FakeCaptureService>? configure = null,
        IVisionService? vision = null)
    {
        var capture = new FakeCaptureService { NextResult = new ScreenCaptureResult { Success = true, Backend = "fake", Width = 2560, Height = 1440 } };
        configure?.Invoke(capture);

        var services = new ServiceCollection()
            .AddSingleton<IScreenCaptureService>(capture)
            .BuildServiceProvider();

        if (vision is not null)
        {
            services = new ServiceCollection()
                .AddSingleton<IScreenCaptureService>(capture)
                .AddSingleton<IVisionService>(vision)
                .BuildServiceProvider();
        }

        return (new CaptureScreenTool(), capture, services);
    }

    // ------------------------------------------------------------------ tests

    [Fact]
    public async Task ExecuteAsync_ServiceNotRegistered_ReturnsError()
    {
        var tool = new CaptureScreenTool();

        var result = await tool.ExecuteAsync(new Dictionary<string, object>(), CreateContext());

        Assert.True(result.IsError);
        Assert.Contains("not available", GetText(result));
    }

    [Fact]
    public async Task ExecuteAsync_CaptureFails_PropagatesError()
    {
        var (tool, _, services) = Setup(c => c.NextResult = ScreenCaptureResult.Fail("no graphical session"));

        var result = await tool.ExecuteAsync(new Dictionary<string, object>(), CreateContext(services));

        Assert.True(result.IsError);
        Assert.Contains("no graphical session", GetText(result));
    }

    [Fact]
    public async Task ExecuteAsync_AnalyzeFalse_ReturnsPathAndReadImageHint()
    {
        var (tool, capture, services) = Setup();

        var result = await tool.ExecuteAsync(
            new Dictionary<string, object> { ["analyze"] = false, ["output"] = Path.Combine(Path.GetTempPath(), $"insighta-tool-test-{Guid.NewGuid():N}.png") },
            CreateContext(services));
        try
        {
            Assert.False(result.IsError);
            var text = GetText(result);
            Assert.Contains("Screenshot saved", text);
            Assert.Contains("read_image", text);
            Assert.Contains("2560x1440", text);
            Assert.StartsWith(Path.GetTempPath(), capture.RequestedPath);
        }
        finally
        {
            if (capture.RequestedPath is not null) File.Delete(capture.RequestedPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_AnalyzeTrue_NoVision_ReturnsPathWithNote()
    {
        var (tool, capture, services) = Setup();

        var result = await tool.ExecuteAsync(new Dictionary<string, object>(), CreateContext(services));
        try
        {
            Assert.False(result.IsError); // 截图成功，分析不可用不算错误
            Assert.Contains("visual analysis is unavailable", GetText(result));
            Assert.Contains("Screenshot", GetText(result));
        }
        finally
        {
            if (capture.RequestedPath is not null) File.Delete(capture.RequestedPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_AnalyzeTrue_WithVision_ReturnsDescriptionAndFooter()
    {
        var vision = new FakeVisionService { Description = "screenshot of a terminal" };
        var (tool, capture, services) = Setup(vision: vision);

        var result = await tool.ExecuteAsync(new Dictionary<string, object>(), CreateContext(services));
        try
        {
            Assert.False(result.IsError);
            var text = GetText(result);
            Assert.Contains("screenshot of a terminal", text);
            Assert.Contains("[Screenshot:", text); // footer
            Assert.Equal(capture.RequestedPath, vision.Source); // 视觉模型收到截图路径
            Assert.Contains("屏幕截图", vision.Prompt); // 默认中文 prompt
        }
        finally
        {
            if (capture.RequestedPath is not null) File.Delete(capture.RequestedPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DefaultAnalyzeIsTrue_VisionInvoked()
    {
        var vision = new FakeVisionService();
        var (tool, capture, services) = Setup(vision: vision);

        await tool.ExecuteAsync(new Dictionary<string, object>(), CreateContext(services));
        try
        {
            Assert.NotNull(vision.Source); // 默认 analyze=true，视觉模型被调用
        }
        finally
        {
            if (capture.RequestedPath is not null) File.Delete(capture.RequestedPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_JsonElementAnalyzeFalse_SkipsVision()
    {
        // LLM 参数经 JSON 反序列化，bool 以 JsonElement 形态到达
        var vision = new FakeVisionService();
        var (tool, capture, services) = Setup(vision: vision);

        var args = new Dictionary<string, object> { ["analyze"] = JsonSerializer.SerializeToElement(false) };
        var result = await tool.ExecuteAsync(args, CreateContext(services));
        try
        {
            Assert.False(result.IsError);
            Assert.Null(vision.Source); // analyze=false 不调视觉模型
            Assert.Contains("read_image", GetText(result));
        }
        finally
        {
            if (capture.RequestedPath is not null) File.Delete(capture.RequestedPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DefaultOutputPath_LandsInTempDirectory()
    {
        var (tool, capture, services) = Setup(c => c.NextResult = ScreenCaptureResult.Fail("short-circuit"));

        await tool.ExecuteAsync(new Dictionary<string, object>(), CreateContext(services));

        Assert.NotNull(capture.RequestedPath);
        Assert.StartsWith(Path.GetTempPath(), capture.RequestedPath);
        Assert.EndsWith(".png", capture.RequestedPath);
        Assert.Contains("insighta-capture-", Path.GetFileName(capture.RequestedPath));
    }

    [Fact]
    public async Task ExecuteAsync_VisionThrows_StillReturnsScreenshotPath()
    {
        var vision = new ThrowingVisionService();
        var (tool, capture, services) = Setup(vision: vision);

        var result = await tool.ExecuteAsync(new Dictionary<string, object>(), CreateContext(services));
        try
        {
            Assert.False(result.IsError); // 分析失败不影响截图产物
            Assert.Contains("visual analysis failed", GetText(result));
            Assert.Contains("[Screenshot:", GetText(result));
        }
        finally
        {
            if (capture.RequestedPath is not null) File.Delete(capture.RequestedPath);
        }
    }

    private sealed class ThrowingVisionService : IVisionService
    {
        public Task<string> AnalyzeAsync(string source, string prompt, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("vision endpoint down");
    }
}
