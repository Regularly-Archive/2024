using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Tools;
using InsightaAI.LLM.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// 基座装配断言（cli-runtime-foundation-design.md §2.1 / §3.2）：
/// 放行档豁免、内置工具开关、独立池语义、no-op ask 文案。
/// </summary>
public sealed class CliAgentRuntimeTests
{
    private static CliAgentRuntime CreateRuntime(CliConfig? config = null, Func<AuthConfig, string?, ILlmClient>? clientFactory = null)
    {
        var storage = new JsonlMessageStorage(Path.Combine(Path.GetTempPath(), "insighta-runtime-tests", Guid.NewGuid().ToString("N")));
        return new CliAgentRuntime(
            config ?? new CliConfig(),
            storage,
            new AgentFactory(storage, NullLoggerFactory.Instance, new InsightaAI.LLM.LlmClientFactory()),
            new InsightaAI.LLM.LlmClientFactory(),
            clientFactory);
    }

    [Fact]
    public void CreateNonInteractiveRunToolRegistry_KeepsAgentOwnTools()
    {
        // 放行档豁免（设计 §2.1）：todo/whereami 是 agent 自身簿记，裁剪它们只会
        // 烧审批轮次、不保护任何东西——run 过渡态裁剪名单不得包含该档。
        var runtime = CreateRuntime();
        var registry = runtime.CreateNonInteractiveRunToolRegistry();
        var names = registry.GetDefinitions().Select(d => d.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Contains(AgentOwnToolNames.WhereAmI, names);
        foreach (var todo in AgentOwnToolNames.All.Where(n => n != AgentOwnToolNames.WhereAmI))
            Assert.Contains(todo, names);

        // 审批档与交互工具仍然裁剪
        Assert.DoesNotContain("bash", names);
        Assert.DoesNotContain("write_file", names);
        Assert.DoesNotContain("edit_file", names);
        Assert.DoesNotContain("web_fetch", names);
        Assert.DoesNotContain("web_search", names);
        Assert.DoesNotContain("ask_user", names);

        // 委派族是宿主注册工具（不在 AddBuiltInTools），池中天然不存在
        foreach (var delegation in DelegationToolNames.All)
            Assert.DoesNotContain(delegation, names);
    }

    [Fact]
    public void CreateHostToolPool_RespectsEnableBuiltInToolsSwitch()
    {
        var disabled = CreateRuntime(new CliConfig { EnableBuiltInTools = false });
        Assert.Empty(disabled.CreateHostToolPool().GetDefinitions());

        var enabled = CreateRuntime();
        Assert.NotEmpty(enabled.CreateHostToolPool().GetDefinitions());
    }

    [Fact]
    public void CreateHostToolPool_ReturnsIndependentInstances()
    {
        // 主 Agent 与子代理不共享工具实例（独立 FileReadState 语义，元培拍板）
        var runtime = CreateRuntime();
        Assert.NotSame(runtime.CreateHostToolPool(), runtime.CreateHostToolPool());
    }

    [Fact]
    public async Task CreateNoOpAskUser_ReturnsFixedUnattendedAnswer()
    {
        var runtime = CreateRuntime();
        var tool = runtime.CreateNoOpAskUser();
        var answer = await tool.ExecuteAsync(
            new Dictionary<string, object> { ["question"] = "Should I proceed?", ["choices"] = new[] { "yes", "no" }, ["multiple_select"] = false },
            new ToolExecutionContext { AgentId = "test", ToolCallId = "call_1" });
        var text = Assert.IsType<InsightaAI.LLM.Models.TextBlock>(answer.Content.Single()).Text;
        Assert.Equal(CliAgentRuntime.NoOpAskAnswer, text);
    }
}
