using InsightaAI.Agent;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Stop;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace InsightaAI.Agent.Tests.Tools;

/// <summary>
/// #59 截断参数防护（tool-args-and-file-serialization-design.md §3 Phase 2）：
/// 消息级拦截（MaxTokens + toolCalls → 全部拒绝 + 伪造配对结果 + 合成事件）、
/// LLM 聚合层残缺参数不炸不丢调用、Registry 空参检测文案与豁免。
/// </summary>
public sealed class ToolArgsTruncationGuardTests
{
    private static ToolCallBlock CreateWriteCall(string content) => new()
    {
        Id = "call_w1",
        Name = "write_file",
        Arguments = JsonSerializer.SerializeToElement(new { file_path = "x.txt", content })
    };

    // ---------- 消息级拦截（AgentLoop 集成） ----------

    private static async Task<(List<AgentEvent> Events, MockLlmClient Mock, AgentTurnEndEvent TurnEnd)> RunAgentAsync(
        MockLlmClient mock, int? maxTokens = null)
    {
        var storageDir = Path.Combine(Path.GetTempPath(), $"insighta-trunc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(storageDir);

        var services = new ServiceCollection();
        services.AddSingleton<ILlmClient>(mock);
        services.AddSingleton(new ToolRegistry());
        services.AddSingleton(TestSessionStorage.CreateManager(storageDir));
        using var serviceProvider = services.BuildServiceProvider();

        var config = new AgentConfig
        {
            Id = "truncation-guard-agent",
            Name = "Truncation Guard",
            Model = "test-model",
            MaxToolRounds = 5,
            MaxTokens = maxTokens
        };
        var agent = new Agent(config, serviceProvider);
        var storage = serviceProvider.GetRequiredService<ISessionManager>();
        var session = await storage.CreateSessionAsync("test-model", "mock", workDir: storageDir);

        var events = new List<AgentEvent>();
        await foreach (var evt in agent.RunStreamAsync(
            "Write the big file.",
            new AgentContext { SessionId = session.Id }))
        {
            events.Add(evt);
        }

        return (events, mock, events.OfType<AgentTurnEndEvent>().Single());
    }

    [Fact]
    public async Task MaxTokensWithToolCalls_Should_RejectAll_SynthesizeEvents_AndPairToolResult()
    {
        var mock = new MockLlmClient(
            firstResponseToolCalls: [CreateWriteCall("huge content")],
            firstFinishReason: DoneReason.MaxTokens,
            // MockLlmClient 对带 toolCalls 的首响应默认强制 ToolCalls；显式覆盖为
            // 截断现场的真实 finish（glm-5.3-flash 4096 掐断）
            toolCallsFinishReason: DoneReason.MaxTokens,
            secondResponse: "Done after retry.");

        var (events, mockClient, turnEnd) = await RunAgentAsync(mock);

        // 拒绝事件成对出现，错误文案带截断指引（区分于空 registry 的 "not found"）
        var start = Assert.Single(events.OfType<AgentToolStartEvent>());
        Assert.Equal("write_file", start.ToolName);
        var end = Assert.Single(events.OfType<AgentToolEndEvent>());
        Assert.True(end.IsError);
        Assert.Contains("truncated", end.ResultPreview, StringComparison.OrdinalIgnoreCase);
        // 未配置 MaxTokens → 中性措辞（对配置值/模型上限/adapter 兜底三种成因都为真），
        // 不注入猜测的数字（pi final review P1）
        Assert.Contains("the response hit the output token limit", end.ResultPreview);
        Assert.DoesNotContain("token limit (", end.ResultPreview);

        // 第二轮请求中 assistant tool_use 与伪造 tool_result 严格配对（Anthropic 硬约束）
        Assert.Equal(2, mockClient.Requests.Count);
        var followUp = mockClient.Requests[1];
        Assert.Contains(followUp.Messages, m =>
            m.Role == MessageRole.ToolResult && m.ToolCallId == "call_w1");
        Assert.Contains(followUp.Messages, m =>
            m.Role == MessageRole.Assistant &&
            m.Content.OfType<ToolCallBlock>().Any(tc => tc.Id == "call_w1"));

        // 模型带着错误结果继续，回合正常完成；被拦截的 MaxTokens 轮不是"交付物截断"
        // （finalResponse 是第二轮的普通完成），Reason 也是 Natural（pi review P1-4）
        Assert.Equal(AgentStatus.Completed, turnEnd.Result!.Status);
        Assert.False(turnEnd.Result.WasTruncated);
        Assert.Equal(TurnEndReason.Natural, turnEnd.Result.Reason);
    }

    [Fact]
    public async Task MaxTokensWithConfiguredBudget_Should_InjectBudgetIntoMessage()
    {
        // 显式配置输出预算（元培拍板：文案取 request.MaxTokens，让模型自己换算
        // 分段大小，不注入静态字节数）
        var mock = new MockLlmClient(
            firstResponseToolCalls: [CreateWriteCall("huge content")],
            firstFinishReason: DoneReason.MaxTokens,
            toolCallsFinishReason: DoneReason.MaxTokens,
            secondResponse: "Done after retry.");

        var (events, _, _) = await RunAgentAsync(mock, maxTokens: 2048);

        var end = Assert.Single(events.OfType<AgentToolEndEvent>());
        Assert.True(end.IsError);
        Assert.Contains("output token limit (2048 tokens)", end.ResultPreview);
        Assert.Contains("well under half of that budget", end.ResultPreview);
        Assert.DoesNotContain("12KB", end.ResultPreview);
    }

    [Fact]
    public async Task MaxTokensWithoutToolCalls_Should_NotIntercept()
    {
        // 纯文本截断走收尾管线，不应出现消息级拦截的伪造 tool_result
        var mock = new MockLlmClient(
            response: "partial text",
            firstFinishReason: DoneReason.MaxTokens,
            secondResponse: "full text now.",
            secondFinishReason: DoneReason.Complete);

        var (events, mockClient, turnEnd) = await RunAgentAsync(mock);

        Assert.DoesNotContain(events, e => e is AgentToolStartEvent or AgentToolEndEvent);
        Assert.DoesNotContain(mockClient.Requests[0].Messages, m => m.Role == MessageRole.ToolResult);
        Assert.Equal(AgentStatus.Completed, turnEnd.Result!.Status);
    }

    // ---------- LLM 聚合层：残缺参数不炸、不丢调用 ----------

    private static async Task<LlmResponse> BuildResponseAsync(params StreamEvent[] events)
    {
        var stream = new LlmStreamImpl(ToAsync(events));
        return await stream.GetResponseAsync();
    }

    private static async IAsyncEnumerable<StreamEvent> ToAsync(StreamEvent[] events)
    {
        foreach (var e in events)
        {
            await Task.Yield();
            yield return e;
        }
    }

    [Fact]
    public async Task FinalizePendingToolCalls_TruncatedJson_KeepsCallWithEmptyObject()
    {
        // 截断现场形态：Start + 参数 delta 被掐断（非法 JSON）+ Done(MaxTokens)
        var response = await BuildResponseAsync(
            new StreamStartEvent { Model = "test-model", Provider = "mock" },
            new ToolCallStartEvent { ContentIndex = 0, ToolName = "write_file", ToolCallId = "call_1" },
            new ToolCallDeltaEvent { ContentIndex = 0, ArgumentsDelta = "{\"file_path\": \"a.txt\", \"cont" },
            new DoneEvent { Reason = DoneReason.MaxTokens });

        var call = Assert.Single(response.Content.OfType<ToolCallBlock>());
        Assert.Equal("write_file", call.Name);
        Assert.Equal(JsonValueKind.Object, call.Arguments.ValueKind);
        Assert.Equal(0, call.Arguments.GetPropertyCount());
    }

    [Fact]
    public async Task NoDoneEvent_Should_FinalizeOnce_AndLeaveEmptyObjectCall()
    {
        // EOF 兜底端到端（pi review P1-3）：流无 DoneEvent → BuildResponseFromEvents
        // 循环后兜底 finalize 一次；即便重复调用也因 pending.Clear() 幂等（不产重复调用）。
        // 伪造 Complete 不触发消息级拦截 → 空参交给 Registry 空参检测兜底（本测试锁
        // 聚合层一侧：调用存在且参数为 {}，Registry 行为由下面空参检测用例覆盖）。
        var response = await BuildResponseAsync(
            new StreamStartEvent { Model = "test-model", Provider = "mock" },
            new ToolCallStartEvent { ContentIndex = 0, ToolName = "write_file", ToolCallId = "call_eof" },
            new ToolCallDeltaEvent { ContentIndex = 0, ArgumentsDelta = "{\"file_path\": \"a.txt\", \"cont" });

        var call = Assert.Single(response.Content.OfType<ToolCallBlock>());
        Assert.Equal("call_eof", call.Id);
        Assert.Equal(JsonValueKind.Object, call.Arguments.ValueKind);
        Assert.Equal(0, call.Arguments.GetPropertyCount());
        // EOF 兜底伪装的 Complete（不是 MaxTokens）——消息级拦截不介入，由 Registry 接住
        Assert.Equal(DoneReason.Complete, response.FinishReason);
    }

    // ---------- Registry 空参检测 ----------

    private static ToolRegistry CreateRegistryWithRequiredTool(bool hasRequired)
    {
        var registry = new ToolRegistry();
        var schema = hasRequired
            ? JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new { file_path = new { type = "string" } },
                required = new[] { "file_path" }
            })
            : JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new { optional_flag = new { type = "boolean" } }
            });
        registry.RegisterFunction(
            "write_file",
            "test tool",
            schema,
            (args, _) => Task.FromResult(ToolResult.FromText(
                $"executed with {args.Count} args")));
        return registry;
    }

    private static ToolCallBlock Call(string rawJson) => new()
    {
        Id = "call_t",
        Name = "write_file",
        Arguments = JsonSerializer.Deserialize<JsonElement>(rawJson)
    };

    private static async Task<ToolResult> ExecuteAsync(ToolRegistry registry, ToolCallBlock call)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return await registry.ExecuteAsync(call, new ToolExecutionContext
        {
            AgentId = "test",
            ToolCallId = call.Id,
            Services = services
        });
    }

    [Fact]
    public async Task ExecuteAsync_EmptyArgsWithRequired_ReturnsCaptureFailureMessage()
    {
        var registry = CreateRegistryWithRequiredTool(hasRequired: true);

        var result = await ExecuteAsync(registry, Call("{}"));

        Assert.True(result.IsError);
        var text = result.Content.OfType<TextBlock>().Single().Text;
        Assert.Contains("empty arguments object", text);
        Assert.Contains("Re-issue", text);
    }

    [Fact]
    public async Task ExecuteAsync_EmptyArgsWithoutRequired_ExecutesNormally()
    {
        var registry = CreateRegistryWithRequiredTool(hasRequired: false);

        var result = await ExecuteAsync(registry, Call("{}"));

        // 无 required 的工具允许合法空参调用——豁免检测，正常进入执行器
        Assert.False(result.IsError);
        Assert.Contains("executed with 0 args",
            result.Content.OfType<TextBlock>().Single().Text);
    }

    [Fact]
    public async Task ExecuteAsync_NonEmptyArgs_SkipsEmptyArgsCheck()
    {
        var registry = CreateRegistryWithRequiredTool(hasRequired: true);

        var result = await ExecuteAsync(registry, Call("{\"file_path\": \"a.txt\"}"));

        // 有参数时不受空参检测影响（Missing 参数类错误交还给工具自身）
        Assert.False(result.IsError);
    }
}
