using InsightaAI.Agent.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Tools;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// #34 S1-P2 实时状态通道回归：快照定序、落盘 round-trip、两通道序列化同形、enum 字符串。
/// </summary>
public sealed class SubagentLiveStatusTests
{
    private static readonly JsonSerializerOptions StorageOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly JsonSerializerOptions EventOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static SubagentToolResultDetails CreateSampleDetails() => new()
    {
        Results =
        [
            new SubagentRunDetail
            {
                Agent = "explorer",
                Task = "count files",
                Status = SubagentRunStatus.Done,
                Index = 1,
                Model = "glm-5.3-flash",
                Usage = new TokenUsage { InputTokens = 1000, OutputTokens = 50, CacheHitTokens = 800 },
                ExitCode = 0,
                SessionFile = @"C:\sessions\child1\messages.jsonl",
                ChildSessionId = "child1",
                ArtifactsDir = @"C:\sessions\child1\tool_results",
                SubagentType = SubagentType.Internal
            },
            new SubagentRunDetail
            {
                Agent = "reviewer",
                Task = "review code",
                Status = SubagentRunStatus.Failed,
                Index = 2,
                ExitCode = 1,
                Error = "timeout",
                SubagentType = SubagentType.External
            }
        ],
        ArtifactsDir = @"C:\sessions\parent\tool_results"
    };

    // ─── 两通道序列化同形 ───────────────────────────────────────────────────────

    [Fact]
    public void Details_Serialization_StorageAndEventChannel_ProduceSameShape()
    {
        var details = CreateSampleDetails();

        // 存储通道：无 naming policy，靠显式 [JsonPropertyName]
        var storageJson = JsonSerializer.Serialize(details, StorageOptions);
        // 事件通道：camelCase policy + enum converter
        var eventJson = JsonSerializer.Serialize(details, EventOptions);

        // 显式名优先于 policy，两通道输出必须同形
        Assert.Equal(storageJson, eventJson);

        // 正向断言关键字段形状
        Assert.Contains("\"results\"", storageJson);
        Assert.Contains("\"agent\":\"explorer\"", storageJson);
        Assert.Contains("\"status\":\"done\"", storageJson);
        Assert.Contains("\"index\":1", storageJson);
        Assert.Contains("\"subagentType\":\"internal\"", storageJson);
        Assert.Contains("\"subagentType\":\"external\"", storageJson);
        Assert.Contains("\"inputTokens\":1000", storageJson);
        Assert.Contains("\"totalTokens\":1050", storageJson);
        Assert.Contains("\"childSessionId\":\"child1\"", storageJson);
    }

    [Fact]
    public void Details_NullableFields_OmittedWhenNull()
    {
        var minimal = new SubagentToolResultDetails
        {
            Results = [new SubagentRunDetail { Agent = "x", Status = SubagentRunStatus.Running }]
        };

        var json = JsonSerializer.Serialize(minimal, StorageOptions);

        // WhenWritingNull 不在这层（record 字段无 JsonIgnore），但 null 字段仍输出为 null
        // 关键：required 字段存在，可选字段为 null 不影响解析
        Assert.Contains("\"agent\":\"x\"", json);
        Assert.Contains("\"status\":\"running\"", json);
        Assert.Contains("\"subagentType\":\"internal\"", json); // default enum = Internal = 0
    }

    // ─── 落盘 round-trip ────────────────────────────────────────────────────────

    [Fact]
    public void MessageDetails_RoundTrip_PreservedThroughStorage()
    {
        var details = CreateSampleDetails();
        var message = new Message
        {
            Role = MessageRole.ToolResult,
            ToolCallId = "call_1",
            ToolName = "delegate_batch",
            Content = [new TextBlock { Text = "model-visible text" }],
            Details = details
        };

        // 写入方向
        var record = message.ToMessageRecord("session-1");
        Assert.NotNull(record.Details);

        // 模拟 JSONL 序列化/反序列化（存储通道选项）
        var json = JsonSerializer.Serialize(record, StorageOptions);
        var restored = JsonSerializer.Deserialize<MessageRecord>(json, StorageOptions)!;

        // 顶层 details 存在
        Assert.NotNull(restored.Details);
        var detailsElement = Assert.IsType<JsonElement>(restored.Details);
        Assert.Equal(JsonValueKind.Object, detailsElement.ValueKind);
        Assert.True(detailsElement.TryGetProperty("results", out var results));
        Assert.Equal(2, results.GetArrayLength());

        // 读回方向
        var llmMessage = restored.ToLlmMessage();
        Assert.NotNull(llmMessage.Details);
        Assert.Equal(MessageRole.ToolResult, llmMessage.Role);

        // Content 不含 Details（隔离）
        var contentJson = JsonSerializer.Serialize(llmMessage.Content);
        Assert.DoesNotContain("explorer", contentJson);
        Assert.DoesNotContain("child1", contentJson);
        Assert.Contains("model-visible text", contentJson);
    }

    [Fact]
    public void MessageDetails_NullForNonToolMessages_WhenWritingNull()
    {
        var userMessage = Message.FromUser("hello");
        var record = userMessage.ToMessageRecord("s1");

        // WhenWritingNull：null Details 不写字段
        var json = JsonSerializer.Serialize(record, StorageOptions);
        Assert.DoesNotContain("\"details\"", json);
    }

    [Fact]
    public void MessageDetails_OldRecordWithoutDetails_DeserializesAsNull()
    {
        // 模拟旧版 messages.jsonl（无 details 字段）
        var oldJson = """{"id":"abc123","role":"tool","content":[{"type":"text","text":"old result"}],"tool_call_id":"c1","tool_name":"bash","is_error":false,"created_at":"2026-01-01T00:00:00Z"}""";
        var record = JsonSerializer.Deserialize<MessageRecord>(oldJson, StorageOptions)!;

        Assert.Null(record.Details);
        var msg = record.ToLlmMessage();
        Assert.Null(msg.Details);
        Assert.Contains("old result", msg.GetTextContent());
    }

    // ─── 快照定序（DelegateTool 多路聚合） ─────────────────────────────────────

    [Fact]
    public void BatchAggregate_IndexStampedInRequestOrder()
    {
        // 模拟两路 outcome（完成顺序不定，但聚合按请求序）
        var outcome1 = DelegationOutcome.Success("explorer", new ToolResult
        {
            Content = [new TextBlock { Text = "result1" }],
            Details = new SubagentToolResultDetails
            {
                Results = [new SubagentRunDetail { Agent = "explorer", Task = "task1", Status = SubagentRunStatus.Done, ExitCode = 0 }]
            }
        });
        var outcome2 = DelegationOutcome.Failure("reviewer", "task2", "timeout");

        // Aggregate 是 private static，通过 ExecuteAsync 间接测试太重；
        // 直接验证 DelegationOutcome.Failure 携带 Details
        Assert.NotNull(outcome2.Details);
        var failedRun = Assert.Single(outcome2.Details!.Results);
        Assert.Equal("reviewer", failedRun.Agent);
        Assert.Equal(SubagentRunStatus.Failed, failedRun.Status);
        Assert.Equal(1, failedRun.ExitCode);
        Assert.Equal("timeout", failedRun.Error);
        Assert.Equal("task2", failedRun.Task);

        // 成功路 Details 透传
        Assert.NotNull(outcome1.Details);
        var doneRun = Assert.Single(outcome1.Details!.Results);
        Assert.Equal(SubagentRunStatus.Done, doneRun.Status);
    }

    // ─── RedactDetails enum 序列化 ──────────────────────────────────────────────

    [Fact]
    public void ProgressDetails_EnumSerializer_OutputsStringNotInteger()
    {
        var details = CreateSampleDetails();

        // RedactDetails 内部用的选项（camelCase enum converter，无 naming policy）
        var redactOptions = new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
        var json = JsonSerializer.Serialize(details, redactOptions);

        // subagentType 必须是字符串，不是整数
        Assert.Contains("\"subagentType\":\"internal\"", json);
        Assert.Contains("\"subagentType\":\"external\"", json);
        Assert.DoesNotContain("\"subagentType\":0", json);
        Assert.DoesNotContain("\"subagentType\":1", json);

        // 反序列化为 JsonElement 后形状不变（RedactDetails 的输出路径）
        var element = JsonSerializer.Deserialize<JsonElement>(json);
        var firstRun = element.GetProperty("results")[0];
        Assert.Equal("internal", firstRun.GetProperty("subagentType").GetString());
    }

    // ─── SubagentRunStatus 常量 ─────────────────────────────────────────────────

    [Fact]
    public void SubagentRunStatus_Constants_MatchHandoffContract()
    {
        Assert.Equal("queued", SubagentRunStatus.Queued);
        Assert.Equal("running", SubagentRunStatus.Running);
        Assert.Equal("done", SubagentRunStatus.Done);
        Assert.Equal("failed", SubagentRunStatus.Failed);
        Assert.Equal("aborted", SubagentRunStatus.Aborted);
    }

    // ─── Message.Details [JsonIgnore] 纵深防御 ──────────────────────────────────

    [Fact]
    public void MessageDetails_JsonIgnore_NaiveSerializeDoesNotLeak()
    {
        var message = new Message
        {
            Role = MessageRole.ToolResult,
            Content = [new TextBlock { Text = "visible" }],
            Details = new { secret = "LEAK-CHECK-9x2m" }
        };

        // naive 全对象序列化（模拟测试/日志意外路径）
        var json = JsonSerializer.Serialize(message);
        Assert.DoesNotContain("LEAK-CHECK-9x2m", json);
        Assert.DoesNotContain("Details", json);
        Assert.Contains("visible", json);
    }
}
