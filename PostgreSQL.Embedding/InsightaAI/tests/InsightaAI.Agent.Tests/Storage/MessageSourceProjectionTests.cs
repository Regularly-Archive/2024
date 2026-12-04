using System.Text.Json;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.LLM.Models;
using Xunit;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// Message.Source 三层投影测试（stop-decision-design.md §4.6）：
/// MessageRecord 写入 "system_injection"、常规消息 WhenWritingNull 不写字段（JSONL 逐字节不变）、
/// ToLlmMessage 全 role 分支读回 Source、LLM 序列化不泄漏（[JsonIgnore] 纵深防御）。
/// </summary>
public class MessageSourceProjectionTests
{
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void SystemInjection_WrittenAsWireString()
    {
        var message = Message.FromUser("<system-reminder>continue</system-reminder>")
            with
        { Source = MessageSource.SystemInjection };

        var record = MessageConverters.ToMessageRecord(message, sessionId: "s1");

        Assert.Equal("system_injection", record.Source);
    }

    [Fact]
    public void NormalUserMessage_SourceNull_OmitsJsonField()
    {
        var message = Message.FromUser("hello from the real user");
        var record = MessageConverters.ToMessageRecord(message, sessionId: "s1");

        Assert.Null(record.Source);

        var json = JsonSerializer.Serialize(record, WireOptions);
        Assert.DoesNotContain("\"source\"", json);
    }

    [Fact]
    public void SystemInjectionMessage_JsonContainsSourceField()
    {
        var message = Message.FromUser("note") with { Source = MessageSource.SystemInjection };
        var record = MessageConverters.ToMessageRecord(message, sessionId: "s1");

        var json = JsonSerializer.Serialize(record, WireOptions);
        Assert.Contains("\"source\":\"system_injection\"", json);
    }

    [Fact]
    public void ToLlmMessage_UserBranch_RestoresSource()
    {
        var record = new MessageRecord
        {
            SessionId = "s1",
            Role = "user",
            Content = [new TextContent { Text = "hi" }],
            Source = "system_injection"
        };

        var message = MessageConverters.ToLlmMessage(record);

        Assert.Equal(MessageSource.SystemInjection, message.Source);
    }

    [Fact]
    public void ToLlmMessage_ToolBranch_RestoresSource()
    {
        var record = new MessageRecord
        {
            SessionId = "s1",
            Role = "tool",
            ToolCallId = "call-1",
            ToolName = "bash",
            Content = [new TextContent { Text = "output" }],
            Source = "system_injection"
        };

        var message = MessageConverters.ToLlmMessage(record);

        Assert.Equal(MessageRole.ToolResult, message.Role);
        Assert.Equal(MessageSource.SystemInjection, message.Source);
    }

    [Fact]
    public void OldRecordWithoutSource_RoundTripsNull()
    {
        var record = new MessageRecord
        {
            SessionId = "s1",
            Role = "user",
            Content = [new TextContent { Text = "legacy" }]
        };

        var message = MessageConverters.ToLlmMessage(record);

        Assert.Null(message.Source);
    }

    [Fact]
    public void LlmWireSerialization_DoesNotLeakSource()
    {
        var message = Message.FromUser("injected note") with { Source = MessageSource.SystemInjection };

        var json = JsonSerializer.Serialize(message, WireOptions);

        // [JsonIgnore] 纵深防御：naive 序列化（适配器外的任何代码路径）也不得泄漏 Source。
        Assert.DoesNotContain("Source", json);
        Assert.DoesNotContain("source", json);
    }

    [Fact]
    public void FullRoundTrip_PreservesSource()
    {
        var original = Message.FromUser("<system-reminder>nudge</system-reminder>")
            with
        { Source = MessageSource.SystemInjection };

        var record = MessageConverters.ToMessageRecord(original, sessionId: "s1");
        var restored = MessageConverters.ToLlmMessage(record);

        Assert.Equal(MessageSource.SystemInjection, restored.Source);
        Assert.Equal(original.Content.Single(), restored.Content.Single());
    }
}
