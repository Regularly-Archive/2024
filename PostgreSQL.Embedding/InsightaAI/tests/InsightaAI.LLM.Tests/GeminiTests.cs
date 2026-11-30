using InsightaAI.LLM.Abstractions;
using InsightaAI.Agent.Abstractions;
using InsightaAI.LLM.Gemini;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using System.Text.Json;
using Xunit;

namespace InsightaAI.LLM.Tests;

/// <summary>
/// Google Gemini 适配器测试
/// </summary>
public class GeminiTests : TestBase
{
    [Fact]
    public void Factory_Should_Register_Gemini_Adapter()
    {
        Assert.True(Factory.HasAdapter("gemini"));
    }

    [Fact]
    public void Factory_Should_Create_Gemini_Client()
    {
        if (!Config.HasGemini)
        {
            // 仅验证工厂逻辑
            var config = new ProviderConfig { ApiKey = "test-key" };
            var client = Factory.Create("gemini", config);
            Assert.NotNull(client);
            Assert.Equal("gemini", client.AdapterName);
            return;
        }

        var realClient = CreateGeminiClient();
        Assert.NotNull(realClient);
    }

    [Fact]
    public async Task Gemini_Should_Stream_Simple_Completion()
    {
        if (!Config.HasGemini || Config.SkipRealApiCalls)
        {
            return;
        }

        var client = CreateGeminiClient()!;
        var request = new LlmRequest
        {
            Model = Config.GeminiModel,
            Messages = [Message.FromUser("Say 'Hello, World!' and nothing else.")],
            MaxTokens = 50
        };

        var stream = client.Streaming(request);
        var response = await PrintStreamAsync(stream);

        Assert.NotNull(response);
        Assert.NotEmpty(response.Content);
        Assert.Contains("Hello", response.GetTextContent());
    }

    [Fact]
    public async Task Gemini_Should_Handle_Tool_Calls()
    {
        if (!Config.HasGemini || Config.SkipRealApiCalls)
        {
            return;
        }

        var client = CreateGeminiClient()!;
        var request = new LlmRequest
        {
            Model = Config.GeminiModel,
            Messages = [Message.FromUser("What's the weather in Beijing?")],
            Tools = [CreateWeatherTool()],
            MaxTokens = 200
        };

        var stream = client.Streaming(request);
        var response = await PrintStreamAsync(stream);

        Assert.NotNull(response);
        Assert.True(response.GetToolCalls().Length > 0, "Expected tool calls in response");

        var toolCall = response.GetToolCalls()[0];
        Assert.Equal("get_weather", toolCall.Name);
    }

    [Fact]
    public async Task Gemini_Should_Complete_Without_Streaming()
    {
        if (!Config.HasGemini || Config.SkipRealApiCalls)
        {
            return;
        }

        var client = CreateGeminiClient()!;
        var request = new LlmRequest
        {
            Model = Config.GeminiModel,
            Messages = [Message.FromUser("Say 'OK' and nothing else.")],
            MaxTokens = 50
        };

        var response = await client.CompleteAsync(request);

        Assert.NotNull(response);
        Assert.NotEmpty(response.Content);

        var text = response.GetTextContent();
        Console.WriteLine($"[Response Text]: '{text}'");

        Assert.False(string.IsNullOrEmpty(text), "Expected text content in response");
    }

    [Fact]
    public async Task Gemini_Should_Handle_System_Prompt()
    {
        if (!Config.HasGemini || Config.SkipRealApiCalls)
        {
            return;
        }

        var client = CreateGeminiClient()!;
        var request = new LlmRequest
        {
            Model = Config.GeminiModel,
            Messages =
            [
                Message.FromSystem("You are a pirate. Always respond with 'Arrr!'"),
                Message.FromUser("Hello!")
            ],
            MaxTokens = 50
        };

        var stream = client.Streaming(request);
        var response = await PrintStreamAsync(stream);

        Assert.NotNull(response);
        Assert.NotEmpty(response.Content);
    }

    // ---------- 纯解析测试（不依赖真实 API；magpie gemini endpoint 兼容性回归） ----------

    private static GeminiAdapter CreateAdapter() => new();

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void ParseStreamEvent_FunctionCallChunk_EmitsCompositeStartEnd()
    {
        // magpie 实测回归：Gemini 流式 chunk 的 functionCall 是完整对象（无 delta 增量），
        // 单 chunk 内以复合事件同时表达 Start+End（对齐 OpenAIResponseAdapter 事件序）。
        // - 曾只发 Start：args 丢失，工具执行收到 "{}"（bash Missing required parameter）。
        // - 曾只发 End：desktop 直播渲染无 toolCallStart 占位可对齐，静默丢帧。
        var adapter = CreateAdapter();
        var data = Json("""
            {
              "candidates": [{
                "content": {
                  "parts": [{
                    "functionCall": {
                      "name": "bash",
                      "args": { "command": "echo magpie-ok" },
                      "id": "call_abc123"
                    }
                  }]
                }
              }]
            }
            """);

        var ev = adapter.ParseStreamEvent("message", data);

        var composite = Assert.IsType<CompositeStreamEvent>(ev);
        Assert.Equal(2, composite.Events.Count);

        var start = Assert.IsType<ToolCallStartEvent>(composite.Events[0]);
        Assert.Equal("bash", start.ToolName);
        Assert.Equal("call_abc123", start.ToolCallId);
        Assert.Equal(0, start.ContentIndex);

        var end = Assert.IsType<ToolCallEndEvent>(composite.Events[1]);
        Assert.Equal("bash", end.ToolCall.Name);
        Assert.Equal("call_abc123", end.ToolCall.Id);
        Assert.Equal("echo magpie-ok", end.ToolCall.Arguments.GetProperty("command").GetString());
    }

    [Fact]
    public void ParseStreamEvent_ThoughtPart_EmitsThinkingDelta()
    {
        // thought:true 是上游模型的思考，映射为 thinking 事件，不混入正文。
        var adapter = CreateAdapter();
        var data = Json("""
            {
              "candidates": [{
                "content": {
                  "parts": [{ "text": "let me think", "thought": true }]
                }
              }]
            }
            """);

        var ev = adapter.ParseStreamEvent("message", data);

        var thinking = Assert.IsType<ThinkingDeltaEvent>(ev);
        Assert.Equal("let me think", thinking.Delta);
    }

    [Fact]
    public void ParseStreamEvent_ThoughtAndFunctionCall_PrioritizesFunctionCall()
    {
        // thought part 不得挡住 functionCall（旧实现只取 parts[0]，text 分支先命中）。
        var adapter = CreateAdapter();
        var data = Json("""
            {
              "candidates": [{
                "content": {
                  "parts": [
                    { "text": "reasoning...", "thought": true },
                    { "functionCall": { "name": "bash", "args": { "command": "dir" } } }
                  ]
                }
              }]
            }
            """);

        var ev = adapter.ParseStreamEvent("message", data);

        var composite = Assert.IsType<CompositeStreamEvent>(ev);
        // thought 前置保留（不再被丢弃），functionCall 仍紧随其后不被挡住。
        Assert.Equal(3, composite.Events.Count);
        var thinking = Assert.IsType<ThinkingDeltaEvent>(composite.Events[0]);
        Assert.Equal("reasoning...", thinking.Delta);
        Assert.IsType<ToolCallStartEvent>(composite.Events[1]);
        var end = Assert.IsType<ToolCallEndEvent>(composite.Events[2]);
        Assert.Equal("bash", end.ToolCall.Name);
        Assert.Equal("dir", end.ToolCall.Arguments.GetProperty("command").GetString());
    }

    [Fact]
    public void ParseStreamEvent_TextThenFunctionCall_IncludesTextInComposite()
    {
        // 同 chunk 携带正文 text + functionCall：正文不得被 return 丢弃，
        // 必须作为复合首事件前置（review Minor#2 修复锁定）。
        var adapter = CreateAdapter();
        var data = Json("""
            {
              "candidates": [{
                "content": {
                  "parts": [
                    { "text": "Let me run that for you." },
                    { "functionCall": { "name": "bash", "args": { "command": "dir" } } }
                  ]
                }
              }]
            }
            """);

        var ev = adapter.ParseStreamEvent("message", data);

        var composite = Assert.IsType<CompositeStreamEvent>(ev);
        Assert.Equal(3, composite.Events.Count);
        var text = Assert.IsType<TextDeltaEvent>(composite.Events[0]);
        Assert.Equal("Let me run that for you.", text.Delta);
        Assert.IsType<ToolCallStartEvent>(composite.Events[1]);
        Assert.IsType<ToolCallEndEvent>(composite.Events[2]);
    }

    [Fact]
    public void ParseStreamEvent_MultipleFunctionCalls_TakesFirstOnly()
    {
        // 已知局限 pin：单 chunk 多 functionCall 只取第一个（并行调用撞 ContentIndex=0）。
        var adapter = CreateAdapter();
        var data = Json("""
            {
              "candidates": [{
                "content": {
                  "parts": [
                    { "functionCall": { "name": "bash", "args": { "command": "echo a" } } },
                    { "functionCall": { "name": "grep", "args": { "pattern": "x" } } }
                  ]
                }
              }]
            }
            """);

        var ev = adapter.ParseStreamEvent("message", data);

        var composite = Assert.IsType<CompositeStreamEvent>(ev);
        var end = Assert.IsType<ToolCallEndEvent>(composite.Events[^1]);
        Assert.Equal("bash", end.ToolCall.Name);
    }

    [Fact]
    public void ParseStreamEvent_PlainText_EmitsTextDelta()
    {
        var adapter = CreateAdapter();
        var data = Json("""
            {
              "candidates": [{
                "content": { "parts": [{ "text": "PONG" }] }
              }]
            }
            """);

        var ev = adapter.ParseStreamEvent("message", data);

        var delta = Assert.IsType<TextDeltaEvent>(ev);
        Assert.Equal("PONG", delta.Delta);
    }

    [Fact]
    public void ParseResponse_ThoughtParts_AreExcludedFromContent()
    {
        var adapter = CreateAdapter();
        var response = Json("""
            {
              "candidates": [{
                "finishReason": "STOP",
                "content": {
                  "parts": [
                    { "text": "thinking out loud", "thought": true },
                    { "text": "PONG" }
                  ]
                }
              }],
              "usageMetadata": { "promptTokenCount": 5, "candidatesTokenCount": 2 }
            }
            """);

        var result = adapter.ParseResponse(response);

        Assert.Equal("PONG", result.GetTextContent());
    }
}
