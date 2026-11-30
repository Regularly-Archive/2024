using System.Net;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Gemini;
using InsightaAI.LLM.Models;

namespace InsightaAI.LLM.Tests;

/// <summary>
/// CompositeStreamEvent 泵级回归：adapter 产出的复合事件必须在 DefaultLlmClient
/// 泵边界展开为标准事件序列，下游永远不见 Composite 类型本身。
/// 场景对应 magpie 实测 chunk 形态：functionCall 完整对象（1 chunk）→ finishReason（1 chunk）。
/// </summary>
public sealed class CompositeStreamEventTests
{
    [Fact]
    public async Task Pump_Should_Expand_Composite_Into_Standard_Sequence()
    {
        var payload = """
            data: {"candidates":[{"content":{"parts":[{"functionCall":{"name":"bash","args":{"command":"echo hi"},"id":"call_x1"}}],"role":"model"},"index":0}]}

            data: {"candidates":[{"content":{"parts":[],"role":"model"},"finishReason":"STOP","index":0}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":5,"totalTokenCount":15}}
            """;
        using var http = new HttpClient(new SseHandler(payload));
        var factory = new LlmClientFactory(http).RegisterAdapter(new GeminiAdapter());
        using var client = factory.Create("gemini", new ProviderConfig { ApiKey = "test-key" });

        using var stream = client.Streaming(new LlmRequest
        {
            Model = "test-model",
            Messages = [Message.FromUser("run echo")]
        });
        var events = new List<StreamEvent>();
        await foreach (var item in stream)
            events.Add(item);

        // 复合事件不得泄漏到下游
        Assert.DoesNotContain(events, e => e is CompositeStreamEvent);

        // 展开为标准序列：StreamStart(client 发) → Start → End → Done
        Assert.Collection(
            events,
            e => Assert.IsType<StreamStartEvent>(e),
            e => Assert.IsType<ToolCallStartEvent>(e),
            e => Assert.IsType<ToolCallEndEvent>(e),
            e => Assert.IsType<DoneEvent>(e));

        var start = (ToolCallStartEvent)events[1];
        Assert.Equal("bash", start.ToolName);
        Assert.Equal("call_x1", start.ToolCallId);

        var end = (ToolCallEndEvent)events[2];
        Assert.Equal("bash", end.ToolCall.Name);
        Assert.Equal("call_x1", end.ToolCall.Id);
        Assert.Equal("echo hi", end.ToolCall.Arguments.GetProperty("command").GetString());

        // 聚合路径：Start+End 序列产出完整工具调用块（Responses 同款形态）
        var response = await stream.GetResponseAsync();
        var toolCall = Assert.Single(response.Content.OfType<ToolCallBlock>());
        Assert.Equal("bash", toolCall.Name);
        Assert.Equal("call_x1", toolCall.Id);
        Assert.Equal("echo hi", toolCall.Arguments.GetProperty("command").GetString());
        Assert.Equal(DoneReason.Complete, response.FinishReason);
    }

    [Fact]
    public async Task Pump_Should_Aggregate_Two_Chunked_FunctionCalls()
    {
        // magpie 实测并行调用形态（2026-11-30 探针）：两个 functionCall 分装在
        // 两个独立 chunk（各含一个完整 functionCall part），不是单 chunk 双 part。
        // 每 chunk 产出一对 [Start, End] 复合，聚合器按不同 id 收两个调用。
        var payload = """
            data: {"candidates":[{"content":{"parts":[{"functionCall":{"name":"get_weather","args":{"city":"Tokyo"},"id":"call_aaa"}}],"role":"model"},"index":0}]}

            data: {"candidates":[{"content":{"parts":[{"functionCall":{"name":"get_time","args":{},"id":"call_bbb"}}],"role":"model"},"index":0}]}

            data: {"candidates":[{"content":{"parts":[],"role":"model"},"finishReason":"STOP","index":0}]}
            """;
        using var http = new HttpClient(new SseHandler(payload));
        var factory = new LlmClientFactory(http).RegisterAdapter(new GeminiAdapter());
        using var client = factory.Create("gemini", new ProviderConfig { ApiKey = "test-key" });

        using var stream = client.Streaming(new LlmRequest
        {
            Model = "test-model",
            Messages = [Message.FromUser("parallel calls")]
        });
        var events = new List<StreamEvent>();
        await foreach (var item in stream)
            events.Add(item);

        // 两对 Start+End + 首尾 StreamStart/Done，零复合泄漏
        Assert.Equal(6, events.Count);
        Assert.Equal(2, events.Count(e => e is ToolCallStartEvent));
        Assert.Equal(2, events.Count(e => e is ToolCallEndEvent));
        Assert.DoesNotContain(events, e => e is CompositeStreamEvent);

        // 聚合出两个完整 ToolCallBlock（无重复、无空 args 占位残留）
        var response = await stream.GetResponseAsync();
        var calls = response.Content.OfType<ToolCallBlock>().ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal("get_weather", calls[0].Name);
        Assert.Equal("Tokyo", calls[0].Arguments.GetProperty("city").GetString());
        Assert.Equal("get_time", calls[1].Name);
        Assert.Equal("{}", calls[1].Arguments.GetRawText());
    }

    private sealed class SseHandler(string payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "text/event-stream")
            });
    }
}
