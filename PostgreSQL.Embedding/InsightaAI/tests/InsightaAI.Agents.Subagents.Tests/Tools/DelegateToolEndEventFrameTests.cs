using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Apps.Run;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Catalog;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;

namespace InsightaAI.Agents.Subagents.Tests.Tools;

/// <summary>
/// #34 S1 实帧验证：真实 DelegateTool → CliSubagentDelegationHandler → ToolResultProcessor →
/// ToolCallExecutor → AgentToolEndEvent → RunJsonlWriter 的完整链路，锁定桌面事件通道的实际
/// wire 输出（宽预览 + details 结构化载荷）。子代理 LLM 用 stub 适配器，序列化路径全真。
/// </summary>
public sealed class DelegateToolEndEventFrameTests
{
    private const string ChildSessionId = "a1b2c3d4e5f6";
    private const string ChildSessionFile = @"C:\Users\x\.insighta\sessions\a1b2c3d4e5f6\messages.jsonl";
    private const string ChildArtifactsDir = @"C:\Users\x\.insighta\sessions\a1b2c3d4e5f6\tool_results";

    [Fact]
    public async Task DelegateToolEnd_CarriesWidePreview_AndSubagentDetails_OnWire()
    {
        // 1500 字符子代理输出：验证带宽 > 100（旧实现会被切到 103）
        var childOutput = new string('x', 1500) + " END-OF-RESEARCH";
        var definition = new InsightaSubagentDefinition { Id = "researcher", Name = "Researcher" };
        var toolRegistry = new ToolRegistry();
        toolRegistry.Register(new DelegateTool(new CliSubagentDelegationHandler(
            new FixedCatalog(definition),
            new SubagentDispatcher([new StubAdapter(childOutput,
                model: "glm-5.3-flash",
                sessionId: ChildSessionId,
                sessionReference: ChildSessionFile,
                artifactsDir: ChildArtifactsDir,
                usage: new TokenUsage { InputTokens = 12345, OutputTokens = 678, CacheHitTokens = 400 })]),
            "host-user", new BareHostTemplate())));

        var services = new ServiceCollection();
        services.AddSingleton(toolRegistry);
        using var provider = services.BuildServiceProvider();
        var executor = new ToolCallExecutor("cli-agent", "parent-session", DelegateHandler(toolRegistry), provider);

        AgentToolEndEvent? toolEnd = null;
        await foreach (var evt in executor.ExecuteToolsSequentialAsync(
            [new ToolCallBlock
            {
                Id = "call_9f2",
                Name = "delegate",
                Arguments = JsonDocument.Parse("""{ "delegations": [ { "agent_id": "researcher", "task": "调研 DSH" } ] }""").RootElement.Clone()
            }], CancellationToken.None))
        {
            if (evt is AgentToolEndEvent end)
                toolEnd = end;
        }

        // —— 事件（进程内）：宽预览 + 脱敏后的 JsonElement Details（end 与 progress 双通道同形）——
        Assert.NotNull(toolEnd);
        Assert.False(toolEnd!.IsError);
        Assert.NotNull(toolEnd.Details);
        var detailsJson = Assert.IsType<System.Text.Json.JsonElement>(toolEnd.Details);
        var details = detailsJson.Deserialize<SubagentToolResultDetails>(
            new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase) }
            })!;
        var run = Assert.Single(details.Results);
        Assert.Equal("researcher", run.Agent);
        Assert.Equal("glm-5.3-flash", run.Model);
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(ChildSessionId, run.ChildSessionId);
        Assert.Equal(ChildSessionFile, run.SessionFile);
        Assert.Equal(ChildArtifactsDir, run.ArtifactsDir);
        Assert.NotNull(run.Usage);
        Assert.Equal(13023, run.Usage!.TotalTokens);
        Assert.True(toolEnd.ResultPreview!.Length > 100, "事件预览应超过旧 100 字符带宽");
        // PreferPersistence → 预览 = 投影全文 + artifact 脚注：正文与脚注都在
        Assert.Contains("END-OF-RESEARCH", toolEnd.ResultPreview, StringComparison.Ordinal);
        Assert.Contains("[Full output saved as artifact", toolEnd.ResultPreview, StringComparison.Ordinal);

        // —— wire 帧（RunJsonlWriter 真实序列化路径）——
        var sink = new StringWriter();
        var writer = new RunJsonlWriter(sink);
        await writer.AgentEventAsync(toolEnd);
        var frame = sink.ToString();

        Assert.Contains("\"$type\":\"agentToolEnd\"", frame, StringComparison.Ordinal);
        Assert.Contains("\"toolName\":\"delegate\"", frame, StringComparison.Ordinal);
        Assert.Contains("\"details\":{\"results\":[{\"agent\":\"researcher\"", frame, StringComparison.Ordinal);
        Assert.Contains("\"model\":\"glm-5.3-flash\"", frame, StringComparison.Ordinal);
        Assert.Contains("\"exitCode\":0", frame, StringComparison.Ordinal);
        Assert.Contains("\"childSessionId\":\"a1b2c3d4e5f6\"", frame, StringComparison.Ordinal);
        Assert.Contains("\"sessionFile\":", frame, StringComparison.Ordinal);
        Assert.Contains("\"artifactsDir\":", frame, StringComparison.Ordinal);
        Assert.Contains("\"usage\":{\"inputTokens\":12345,\"outputTokens\":678,\"cacheHitTokens\":400", frame, StringComparison.Ordinal);
        // 预览带宽：wire 帧里的 resultPreview 应完整承载子代理输出（非 100 字符截断）
        Assert.Contains("END-OF-RESEARCH", frame, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DelegateToolEnd_MultiEntry_MergesChildDetails_AndSumsUsage()
    {
        var researcherDef = new InsightaSubagentDefinition { Id = "researcher", Name = "Researcher" };
        var reviewerDef = new InsightaSubagentDefinition { Id = "reviewer", Name = "Reviewer" };
        var toolRegistry = new ToolRegistry();
        toolRegistry.Register(new DelegateTool(new CliSubagentDelegationHandler(
            new FixedCatalog([researcherDef, reviewerDef]),
            new SubagentDispatcher([
                new StubAdapter("research done", model: "glm-5.3-flash",
                    sessionId: "sess-r", usage: new TokenUsage { InputTokens = 12345, OutputTokens = 678, CacheHitTokens = 400 },
                    sessionReference: @"C:\x\r\messages.jsonl", artifactsDir: @"C:\x\r\tool_results",
                    serveId: "researcher"),
                new FailingAdapter("rate limit", usage: new TokenUsage { InputTokens = 2100, OutputTokens = 90 },
                    serveId: "reviewer")
            ]),
            "host-user", new BareHostTemplate())));

        var services = new ServiceCollection();
        services.AddSingleton(toolRegistry);
        using var provider = services.BuildServiceProvider();
        var executor = new ToolCallExecutor("cli-agent", "parent-session", DelegateHandler(toolRegistry), provider);

        AgentToolEndEvent? toolEnd = null;
        await foreach (var evt in executor.ExecuteToolsSequentialAsync(
            [new ToolCallBlock
            {
                Id = "call_batch",
                Name = "delegate",
                Arguments = JsonDocument.Parse("""
                    { "delegations": [
                        { "agent_id": "researcher", "task": "t1" },
                        { "agent_id": "reviewer", "task": "t2" } ] }
                    """).RootElement.Clone()
            }], CancellationToken.None))
        {
            if (evt is AgentToolEndEvent end)
                toolEnd = end;
        }

        Assert.NotNull(toolEnd);
        var detailsJson = Assert.IsType<System.Text.Json.JsonElement>(toolEnd!.Details);
        var details = detailsJson.Deserialize<SubagentToolResultDetails>(
            new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase) }
            })!;
        Assert.Equal(2, details.Results.Count);
        Assert.Equal("researcher", details.Results[0].Agent);
        Assert.Equal(0, details.Results[0].ExitCode);
        Assert.Equal("sess-r", details.Results[0].ChildSessionId);
        Assert.Equal("reviewer", details.Results[1].Agent);
        Assert.Equal(1, details.Results[1].ExitCode);
        Assert.Equal("rate limit", details.Results[1].Error);

        // 用量：事件 Details 上是逐条目 TokenUsage；求和键在 ToolResult.Metadata（OTEL 通道）
        Assert.NotNull(details.Results[0].Usage);
        Assert.Equal(12345, details.Results[0].Usage!.InputTokens);
        Assert.NotNull(details.Results[1].Usage);
        Assert.Equal(2100, details.Results[1].Usage!.InputTokens);
        var batchMetadata = executor.Results.Single().Result.Metadata;
        Assert.NotNull(batchMetadata);
        Assert.Equal(12345 + 2100, batchMetadata![SubagentMetadataKeys.InputTokens]);
        Assert.Equal(678 + 90, batchMetadata[SubagentMetadataKeys.OutputTokens]);
    }

    /// <summary>真实执行路径：handler 经 registry 执行（与 AgentLoop 同构，覆盖投影/脱敏/artifact）。</summary>
    private static ToolCallHandler DelegateHandler(ToolRegistry toolRegistry) =>
        async (request, cancellationToken) =>
        {
            var result = await toolRegistry.ExecuteAsync(request.ToolCall, new ToolExecutionContext
            {
                AgentId = "cli-agent",
                ToolCallId = request.ToolCall.Id,
                SessionId = "parent-session"
            });
            return new ToolCallResponse(true, result);
        };

    private sealed class FixedCatalog(params SubagentDefinition[] definitions) : ISubagentCatalog
    {
        public ValueTask<SubagentDefinition?> FindAsync(string id, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(definitions.FirstOrDefault(d => d.Id == id));

        public async IAsyncEnumerable<SubagentDefinition> ListAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var definition in definitions)
                yield return definition;
            await Task.CompletedTask;
        }
    }

    private sealed class StubAdapter(
        string output,
        string? model = null,
        string? sessionId = null,
        string? sessionReference = null,
        string? artifactsDir = null,
        TokenUsage? usage = null,
        string? serveId = null) : ISubagentAdapter
    {
        public bool CanInvoke(SubagentDefinition definition) =>
            definition is InsightaSubagentDefinition insighta && (serveId is null || definition.Id == serveId);

        public Task<SubagentInvocationResult> InvokeAsync(SubagentInvocationRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SubagentInvocationResult
            {
                InvocationId = request.Context.InvocationId ?? "test-invocation",
                Status = SubagentInvocationStatus.Completed,
                Output = output ?? string.Empty,
                SessionId = sessionId,
                SessionReference = sessionReference,
                Model = model,
                ArtifactsDir = artifactsDir,
                Usage = usage
            });
    }

    /// <summary>失败路子代理（handler 层返回 error 结果而非抛异常——失败路也有 usage/details）。</summary>
    private sealed class FailingAdapter(string error, TokenUsage? usage = null, string? serveId = null) : ISubagentAdapter
    {
        public bool CanInvoke(SubagentDefinition definition) =>
            definition is InsightaSubagentDefinition insighta && (serveId is null || definition.Id == serveId);

        public Task<SubagentInvocationResult> InvokeAsync(SubagentInvocationRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SubagentInvocationResult
            {
                InvocationId = request.Context.InvocationId ?? "test-invocation",
                Status = SubagentInvocationStatus.Failed,
                Error = error,
                Usage = usage
            });
    }
}
