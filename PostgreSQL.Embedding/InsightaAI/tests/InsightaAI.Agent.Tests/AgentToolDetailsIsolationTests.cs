using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Harness.Local;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Tools;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// #34 S1 隔离不变量回归：ToolResult.Details 只走事件通道（AgentToolEndEvent.Details），
/// **绝不进入 LLM 上下文或 messages.jsonl 持久化**——否则投影/脱敏/artifact 的降压机制被绕过。
/// AgentLoop 的 LLM 三路径（当轮消息、持久化、回放投影）均为显式字段构造，本测试锁死该构造。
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
    public async Task ToolDetails_Should_RideEvent_But_Never_Enter_LlmContext_Or_Persistence()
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
            services.AddSingleton<IMessageStorage>(new JsonlMessageStorage(storageDir));
            using var serviceProvider = services.BuildServiceProvider();

            var config = new AgentConfig
            {
                Id = "details-agent",
                Name = "Details Agent",
                Model = "test-model",
                MaxToolRounds = 3
            };
            var agent = new Agent(config, serviceProvider);
            var storage = serviceProvider.GetRequiredService<IMessageStorage>();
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

            // 隔离不变量 1：两轮 LLM 请求（含系统提示/工具结果消息）均不含 Details
            Assert.True(mock.Requests.Count >= 2);
            foreach (var request in mock.Requests)
            {
                var payload = JsonSerializer.Serialize(request);
                Assert.DoesNotContain(DetailsMarker, payload, StringComparison.Ordinal);
                Assert.DoesNotContain("secretPath", payload, StringComparison.Ordinal);
            }

            // 隔离不变量 2：messages.jsonl 持久化记录不含 Details
            var records = await storage.GetMessagesAsync(session.Id);
            foreach (var record in records)
            {
                var payload = JsonSerializer.Serialize(record);
                Assert.DoesNotContain(DetailsMarker, payload, StringComparison.Ordinal);
                Assert.DoesNotContain("secretPath", payload, StringComparison.Ordinal);
            }

            // 隔离不变量 3（正向）：模型看到的是投影正文
            var toolRecord = Assert.Single(records, r => r.Role == "tool");
            var toolText = string.Join("\n", toolRecord.ToLlmMessage().Content.OfType<TextBlock>().Select(b => b.Text));
            Assert.Contains("model-visible content only", toolText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(storageDir))
                Directory.Delete(storageDir, recursive: true);
        }
    }
}
