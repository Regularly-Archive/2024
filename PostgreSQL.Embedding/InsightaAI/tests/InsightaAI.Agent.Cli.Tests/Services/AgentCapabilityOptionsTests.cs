using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Tools;
using InsightaAI.LLM.Models;
using InsightaAI.Agents.Subagents.Definitions;
using Xunit;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// 能力开关转译断言（cli-runtime-foundation-design.md §3.1）：授予语义、
/// 排除名单映射、子代理请求→授予映射（含 host 池过滤与 planning 恒关）。
/// </summary>
public sealed class AgentCapabilityOptionsTests
{
    [Fact]
    public void Full_GrantsEverything_NoExclusions()
    {
        var exclusions = AgentCapabilityOptions.Full.ToExcludedToolNames();
        Assert.Empty(exclusions);
    }

    [Fact]
    public void UseMemoryFalse_ExcludesLongTermMemoryToolsOnly()
    {
        // 记忆双维度：UseMemory 只约束长期记忆（MemoryTool 族），不含会话记忆相关工具
        var exclusions = new AgentCapabilityOptions { UseMemory = false }.ToExcludedToolNames();

        Assert.Contains("save_memory", exclusions);
        Assert.Contains("search_memory", exclusions);
        Assert.Contains("get_user_profile", exclusions);
        Assert.DoesNotContain("write_todo", exclusions);
        Assert.DoesNotContain("whereami", exclusions);
    }

    [Fact]
    public void UsePlanningFalse_ExcludesTodoToolsOnly()
    {
        var exclusions = new AgentCapabilityOptions { UsePlanning = false }.ToExcludedToolNames();

        foreach (var todo in InsightaAI.Agent.Tools.BuiltIn.TodoToolNames.All)
            Assert.Contains(todo, exclusions);
        Assert.DoesNotContain("save_memory", exclusions);
        Assert.DoesNotContain("activate_skill", exclusions);
    }

    [Fact]
    public void AllOff_ExcludesEverySwitchedGroup()
    {
        var exclusions = new AgentCapabilityOptions
        {
            UseSkills = false,
            UseMcp = false,
            UseMemory = false,
            UsePlanning = false
        }.ToExcludedToolNames();

        Assert.Contains("activate_skill", exclusions);
        Assert.Contains("list_mcp_tools", exclusions);
        Assert.Contains("search_memory", exclusions);
        Assert.Contains("write_todo", exclusions);
        // 去重：交集成员不重复出现
        Assert.Equal(exclusions.Count, exclusions.Distinct().Count());
    }

    [Fact]
    public void FromSubagentRequest_RestrictedDefault_TurnsEverythingOff()
    {
        // RestrictedDefault（Enable* 全 false）→ 全关（含 planning 恒关）
        var pool = CreatePool("read_file", "grep");
        var capabilities = AgentCapabilityOptions.FromSubagentRequest(
            InsightaSubagentCapabilities.RestrictedDefault, pool);

        Assert.False(capabilities.UseSkills);
        Assert.False(capabilities.UseMcp);
        Assert.False(capabilities.UseMemory);
        Assert.False(capabilities.UsePlanning);
    }

    [Fact]
    public void FromSubagentRequest_RequestedGroupWithoutPoolTools_StaysOff()
    {
        // 请求了 MCP 但 host 池没有 MCP 工具 → 保持关闭（而非事后取工具报错）
        var pool = CreatePool("read_file", "activate_skill", "list_skills");
        var requested = new InsightaSubagentCapabilities { EnableSkills = true, EnableMcp = true };
        var capabilities = AgentCapabilityOptions.FromSubagentRequest(requested, pool);

        Assert.True(capabilities.UseSkills);
        Assert.False(capabilities.UseMcp);
    }

    [Fact]
    public void FromSubagentRequest_Planning_AlwaysOffRegardlessOfRequest()
    {
        // 主规划/子执行分工：todo 是父会话规划视图，子代理恒无（无请求语义入口）
        var pool = CreatePool("write_todo");
        var capabilities = AgentCapabilityOptions.FromSubagentRequest(
            new InsightaSubagentCapabilities(), pool);

        Assert.False(capabilities.UsePlanning);
    }

    private static ToolRegistry CreatePool(params string[] toolNames)
    {
        var registry = new ToolRegistry();
        foreach (var name in toolNames)
        {
            registry.Register(new StubTool(name));
        }
        return registry;
    }

    private sealed class StubTool(string name) : ITool
    {
        public string Name => name;
        public ToolDefinition Definition => new() { Name = name, Description = "stub", Schema = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("{}") };
        public Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context) =>
            Task.FromResult(ToolResult.FromText("stub"));
    }
}
