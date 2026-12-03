using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Context.SystemPrompt;
using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// AgentFactory 派生判据矩阵（StopCheckAssemblyMatrixTests 同模式，判据内联测不出错的教训）：
/// <list type="bullet">
/// <item><see cref="AgentFactory.ShouldSerializeTools"/>：交互 + Default = 阻塞式终端审批在环
/// → 串行（TODO #49 根因修复）；其余象限不触碰配置值。</item>
/// <item><see cref="AgentFactory.ResolveTodoInjectionStrategy"/>：main-ness 判据
/// （AgentConfigOverride is null），与 ShouldAssembleStopCheck 同轴。</item>
/// </list>
/// </summary>
public sealed class AgentFactoryJudgmentMatrixTests
{
    // ── ShouldSerializeTools：2×2 象限 ──

    [Fact]
    public void Chat_InteractiveDefault_Serializes() =>
        // TODO #49 病灶象限：并行下两个 SelectionPrompt / Live 与 Prompt 抢同一 console
        Assert.True(AgentFactory.ShouldSerializeTools(true, PermissionPolicy.Default));

    [Fact]
    public void Chat_FullAccess_DoesNotForceSerial() =>
        // FullAccess 无阻塞 Prompt（ask_user 是 no-op）——尊重用户并行配置
        Assert.False(AgentFactory.ShouldSerializeTools(true, PermissionPolicy.FullAccess));

    [Fact]
    public void RunIpc_NonInteractiveDefault_DoesNotForceSerial() =>
        // run IPC 审批按 id 键控并发安全，无终端约束
        Assert.False(AgentFactory.ShouldSerializeTools(false, PermissionPolicy.Default));

    [Fact]
    public void RunIpcOrSubagent_NonInteractiveFullAccess_DoesNotForceSerial() =>
        Assert.False(AgentFactory.ShouldSerializeTools(false, PermissionPolicy.FullAccess));

    // ── ResolveTodoInjectionStrategy：main-ness 两行 ──

    [Fact]
    public void MainAgent_ChatOrRun_AlwaysInjects()
    {
        // 修复前 run 主代理误入 OnDemand（注释-实现分叉，pi 二轮发现）；
        // 换轴后 chat 与 run 主代理同为 Always
        Assert.Equal(Context.SystemPrompt.TodoInjectionStrategy.Always,
            AgentFactory.ResolveTodoInjectionStrategy(null));
    }

    [Fact]
    public void SubagentOrProfile_OverrideNonNull_OnDemand()
    {
        var override_ = new AgentConfig { Id = "sub", Name = "Sub", Model = "test/model" };
        Assert.Equal(TodoInjectionStrategy.OnDemand,
            AgentFactory.ResolveTodoInjectionStrategy(override_));
    }
}
