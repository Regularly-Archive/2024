using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// Stop 判定管线装配判据矩阵（stop-decision-design.md §4.5 过渡态）。
/// pi review Major#1 的回归锁：判据内联时"chat 对、run 全错"无人能测出——
/// 抽为纯函数后逐行锁定 Default=有人装配 / FullAccess=无人值守不装配 /
/// 子代理与 profile（AgentConfigOverride）即便继承 Default 也排除。
/// </summary>
public sealed class StopCheckAssemblyMatrixTests
{
    private static AgentConfig SubagentOverride() => new()
    {
        Id = "sub-agent",
        Name = "Sub Agent",
        Model = "test/model"
    };

    [Fact]
    public void Chat_DefaultPolicy_Assembles() =>
        Assert.True(AgentFactory.ShouldAssembleStopCheck(true, PermissionPolicy.Default, null, "session-1"));

    [Fact]
    public void RunIpc_DefaultPolicy_Assembles() =>
        // run IPC 与 chat 同为 Default（宿主在环）——同一判据行，不引入入口类型分支
        Assert.True(AgentFactory.ShouldAssembleStopCheck(true, PermissionPolicy.Default, null, "run-session"));

    [Fact]
    public void BareRun_FullAccess_DoesNotAssemble() =>
        Assert.False(AgentFactory.ShouldAssembleStopCheck(true, PermissionPolicy.FullAccess, null, "run-session"));

    [Fact]
    public void ProfileRun_FullAccessPlusOverride_DoesNotAssemble() =>
        Assert.False(AgentFactory.ShouldAssembleStopCheck(
            true, PermissionPolicy.FullAccess, SubagentOverride(), "run-session"));

    [Fact]
    public void Subagent_InheritingDefaultPolicy_DoesNotAssemble() =>
        // chat 父的子代理经 template with 克隆 Default 策略——靠 AgentConfigOverride 排除
        Assert.False(AgentFactory.ShouldAssembleStopCheck(
            true, PermissionPolicy.Default, SubagentOverride(), "child-session"));

    [Fact]
    public void SwitchOff_NeverAssembles() =>
        Assert.False(AgentFactory.ShouldAssembleStopCheck(false, PermissionPolicy.Default, null, "session-1"));

    [Fact]
    public void NoSession_DoesNotAssemble() =>
        Assert.False(AgentFactory.ShouldAssembleStopCheck(true, PermissionPolicy.Default, null, null));

    [Fact]
    public void EmptySessionId_DoesNotAssemble() =>
        // pi 二轮 nit：IsNullOrEmpty 覆盖 null 与空串，空串行一并锁定
        Assert.False(AgentFactory.ShouldAssembleStopCheck(true, PermissionPolicy.Default, null, string.Empty));
}
