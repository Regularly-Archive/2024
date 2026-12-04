using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Harness.Local;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Tools;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// #34 S1-P2 隔离不变量回归：ToolResult.Details 走事件通道（AgentToolEndEvent.Details）
/// 且落盘到 MessageRecord.Details 顶层（供 desktop 回放），但**绝不进入 LLM 上下文**。
/// Message.Details 与 ToolResultState 同族——非 Content 属性，适配器只序列化 Role+Content。
/// 压缩 with 表达式 / 原引用保留时 Details 保留，消息被丢弃/替代时随之销毁。
/// </summary>
public sealed class AgentToolDetailsIsolationTests
{
    private const string DetailsMarker = "UI-DETAIL-MARKER-7q4k";

    private sealed class DetailEmittingTool : ITool
    {
        public string Name => "emit_details";
        public ToolDefinition Definition { get; } = new()
        {
            Name = "emit_details",
            Description = "Emits a result with a details payload.",
            Schema = JsonSerializer.SerializeToElement(new { type = "object" })
        };

        public Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context) =>
            Task.FromResult(new ToolResult
            {
                Content = [new TextBlock { Text = "model-visible content only" }],
                Details = new { marker = DetailsMarker, secretPath = @"C:\x\child\tool_results" }
            });
    }

    [Fact]
    public async Task ToolDetails_Should_RideEvent_And_Persist_But_Never_Enter_LlmContext()
    {
        var storageDir = Path.Combine(Path.GetTempPath(), $"insighta-details-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(storageDir);

            var toolRegistry = new ToolRegistry();
            toolRegistry.Register(new DetailEmittingTool());

            var services = new ServiceCollection();
            var mock = new MockLlmClient(
                firstResponseToolCalls:
                [
                    new ToolCallBlock
                    {
                        Id = "call_d1",
                        Name = "emit_details",
                        Arguments = JsonSerializer.Deserialize<JsonElement>("{}")
                    }
                ],
                secondResponse: "done");
            services.AddSingleton<ILlmClient>(mock);
            services.AddSingleton(toolRegistry);
            services.AddSingleton(TestSessionStorage.CreateManager(storageDir));
            using var serviceProvider = services.BuildServiceProvider();

            var config = new AgentConfig
            {
                Id = "details-agent",
                Name = "Details Agent",
                Model = "test-model",
                MaxToolRounds = 3
            };
            var agent = new Agent(config, serviceProvider);
            var storage = serviceProvider.GetRequiredService<ISessionManager>();
            var session = await storage.CreateSessionAsync("test-model", "mock", workDir: storageDir);

            var events = new List<AgentEvent>();
            await foreach (var evt in agent.RunStreamAsync(
                "emit details",
                new AgentContext { SessionId = session.Id }))
            {
                events.Add(evt);
            }

            // 事件通道：Details 完整透传（桌面卡片数据源）
            var toolEnd = Assert.Single(events.OfType<AgentToolEndEvent>());
            Assert.NotNull(toolEnd.Details);

            // 隔离不变量 1：LLM 请求（含系统提示/工具结果消息）均不含 Details
            Assert.True(mock.Requests.Count >= 2);
            foreach (var request in mock.Requests)
            {
                var payload = JsonSerializer.Serialize(request);
                Assert.DoesNotContain(DetailsMarker, payload, StringComparison.Ordinal);
                Assert.DoesNotContain("secretPath", payload, StringComparison.Ordinal);
            }

            // 落盘正向断言：MessageRecord.Details 顶层携带载荷（desktop 回放数据源）
            var records = await storage.GetMessagesAsync(session.Id);
            var toolRecord = Assert.Single(records, r => r.Role == "tool");
            Assert.NotNull(toolRecord.Details);
            var persistedJson = JsonSerializer.Serialize(toolRecord.Details);
            Assert.Contains(DetailsMarker, persistedJson, StringComparison.Ordinal);

            // 隔离不变量 2：读回后 Details 在 Message.Details 上，但不在 Content 里
            var restored = toolRecord.ToLlmMessage();
            Assert.NotNull(restored.Details);
            var contentJson = JsonSerializer.Serialize(restored.Content);
            Assert.DoesNotContain(DetailsMarker, contentJson, StringComparison.Ordinal);
            Assert.DoesNotContain("secretPath", contentJson, StringComparison.Ordinal);

            // 隔离不变量 3（正向）：模型看到的是投影正文
            var toolText = string.Join("\n", restored.Content.OfType<TextBlock>().Select(b => b.Text));
            Assert.Contains("model-visible content only", toolText, StringComparison.Ordinal);

            // 其它工具消息无 Details（WhenWritingNull 生效）
            foreach (var record in records.Where(r => r.Role != "tool"))
            {
                Assert.Null(record.Details);
            }
        }
        finally
        {
            if (Directory.Exists(storageDir))
                Directory.Delete(storageDir, recursive: true);
        }
    }
}
