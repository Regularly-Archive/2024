using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Cli.Services.Inbox;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Tools;
using InsightaAI.Agent.Tools.BuiltIn;
using InsightaAI.LLM.Abstractions;
using InsightaAI.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// 基座装配断言（cli-runtime-foundation-design.md §2.1 / §3.2）：
/// 内置工具开关、独立池语义、no-op ask 文案。
/// </summary>
public sealed class CliAgentRuntimeTests
{
    private static CliAgentRuntime CreateRuntime(CliConfig? config = null, Func<AuthConfig, string?, ILlmClient>? clientFactory = null)
    {
        var storage = TestSessionStorage.CreateManager(Path.Combine(Path.GetTempPath(), "insighta-runtime-tests", Guid.NewGuid().ToString("N")));
        return new CliAgentRuntime(
            config ?? new CliConfig(),
            storage,
            new AgentFactory(storage, NullLoggerFactory.Instance, new InsightaAI.LLM.LlmClientFactory()),
            new InsightaAI.LLM.LlmClientFactory(),
            clientFactory);
    }

    [Fact]
    public void CreateHostToolPool_KeepsAgentOwnAndInteractiveTools()
    {
        // 通道/策略收束后（设计 D3）过渡态裁剪名单已删：run 恒取全量 host 池，
        // 放行档与交互工具全部保留，工具收窄只由 profile / capability 表达。
        var runtime = CreateRuntime();
        var names = runtime.CreateHostToolPool().GetDefinitions().Select(d => d.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Contains(AgentOwnToolNames.WhereAmI, names);
        foreach (var todo in TodoToolNames.All)
            Assert.Contains(todo, names);
        // search_memory 属放行档但按记忆能力条件注册（Agent.cs MemoryTools.RegisterAll，
        // 不在 AddBuiltInTools）：档位契约约束的是「在场则不得裁剪/不得审批」，不是无条件进基础池。
        Assert.DoesNotContain(AgentOwnToolNames.SearchMemory, names);

        Assert.Contains("bash", names);
        Assert.Contains("write_file", names);
        Assert.Contains("edit_file", names);
        Assert.Contains("web_fetch", names);
        Assert.Contains("web_search", names);

        // ask_user 不在 AddBuiltInTools 中，由策略分支按需注册（D6 两档两形态）
        Assert.DoesNotContain("ask_user", names);

        // 委派族是宿主注册工具（不在 AddBuiltInTools），池中天然不存在
        foreach (var delegation in DelegationToolNames.All)
            Assert.DoesNotContain(delegation, names);
    }

    [Fact]
    public void CreateSubagentToolPool_DropsDelegationFamilyStructurally()
    {
        // 正向投影（设计 §4）：descriptor 即便声明委派族也不进子代理 registry，
        // 深度限 1 由结构保证，ExcludedToolNames 黑名单不再承担该职责。
        var runtime = CreateRuntime();
        var pool = runtime.CreateHostToolPool();
        var registry = CliAgentRuntime.CreateSubagentToolPool(
            "probe",
            ["read_file", .. DelegationToolNames.All],
            pool);
        var names = registry.GetDefinitions().Select(d => d.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("read_file", names);
        foreach (var delegation in DelegationToolNames.All)
            Assert.DoesNotContain(delegation, names);
    }

    [Fact]
    public void CreateSubagentToolPool_AdHocCloneDoesNotInheritSessionSend()
    {
        var pool = CreateRuntime().CreateHostToolPool();
        pool.Register(new SessionSendTool(new HandoffInbox(TestSessionStorage.CreateManager()),
            (_, _, _) => throw new InvalidOperationException("Only the main host may ask for confirmation.")));
        var clonedToolNames = pool.GetRegisteredToolNames().ToArray();

        var clone = CliAgentRuntime.CreateSubagentToolPool("adhoc-test", clonedToolNames, pool);

        Assert.Contains(SessionSendTool.ToolName, clonedToolNames);
        Assert.False(clone.HasTool(SessionSendTool.ToolName));
        Assert.True(clone.HasTool("read_file"));
    }

    [Fact]
    public void CreateSubagentToolPool_AllowedToolsOnlyNarrow_AndRejectsOutOfRange()
    {
        var runtime = CreateRuntime();
        var pool = runtime.CreateHostToolPool();

        var registry = CliAgentRuntime.CreateSubagentToolPool(
            "probe", ["read_file", "grep"], pool, ["read_file"]);
        var names = registry.GetDefinitions().Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("read_file", names);
        Assert.DoesNotContain("grep", names);

        // 越界请求（descriptor 未声明）显式报错
        Assert.Throws<InvalidOperationException>(() =>
            CliAgentRuntime.CreateSubagentToolPool("probe", ["read_file"], pool, ["grep"]));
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
