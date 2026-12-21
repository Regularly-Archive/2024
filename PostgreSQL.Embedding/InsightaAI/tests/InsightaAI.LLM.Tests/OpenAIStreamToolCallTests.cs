using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.LLM.OpenAI;
using System.Reflection;
using System.Text.Json;

namespace InsightaAI.LLM.Tests;

/// <summary>
/// OpenAI 流式首 chunk 复合事件（#59 同族路径）：部分网关在首个 tool_call chunk 就带
/// 完整 arguments（不做增量流式）；只发 Start 会丢参数，聚合后变成 {} 缺参。
/// 解析方法为 private static，用反射直调（纯解析、无网络依赖）。
/// </summary>
public sealed class OpenAIStreamToolCallTests
{
    private static readonly MethodInfo ParseMethod = typeof(OpenAIAdapter).GetMethod(
        "ParseToolCallStreamDelta", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static StreamEvent Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return (StreamEvent)ParseMethod.Invoke(null, [doc.RootElement.Clone()])!;
    }

    [Fact]
    public void FirstChunk_WithNameAndArguments_Should_EmitCompositeStartAndDelta()
    {
        var evt = Parse("""
            {"index":0,"id":"call_1","function":{"name":"write_file","arguments":"{\"file_path\":\"a.txt\"}"}}
            """);

        var composite = Assert.IsType<CompositeStreamEvent>(evt);
        Assert.Equal(2, composite.Events.Count);
        var start = Assert.IsType<ToolCallStartEvent>(composite.Events[0]);
        Assert.Equal("write_file", start.ToolName);
        Assert.Equal("call_1", start.ToolCallId);
        Assert.Equal(0, start.ContentIndex);
        var delta = Assert.IsType<ToolCallDeltaEvent>(composite.Events[1]);
        Assert.Equal("{\"file_path\":\"a.txt\"}", delta.ArgumentsDelta);
        Assert.Equal(0, delta.ContentIndex);
    }

    [Fact]
    public void FirstChunk_WithNameOnly_Should_EmitPlainStart()
    {
        var evt = Parse("""
            {"index":1,"id":"call_2","function":{"name":"bash","arguments":""}}
            """);

        var start = Assert.IsType<ToolCallStartEvent>(evt);
        Assert.Equal("bash", start.ToolName);
        Assert.Equal("call_2", start.ToolCallId);
        Assert.Equal(1, start.ContentIndex);
    }

    [Fact]
    public void SubsequentChunk_WithArgumentsOnly_Should_EmitDelta()
    {
        var evt = Parse("""
            {"index":0,"function":{"arguments":"\"content\":\"x\"}"}}
            """);

        var delta = Assert.IsType<ToolCallDeltaEvent>(evt);
        Assert.Equal("\"content\":\"x\"}", delta.ArgumentsDelta);
    }
}
