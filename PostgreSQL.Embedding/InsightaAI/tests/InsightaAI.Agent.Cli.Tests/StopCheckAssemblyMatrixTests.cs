using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Stop;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// Stop 判定管线装配判据 + 档位矩阵（stop-decision-design.md §4.5）。
/// pi review Major#1 的回归锁：判据内联时"chat 对、run 全错"无人能测出。
/// 装配判据：开关 + 非子代理 + 有会话；档位（ResolveStopCheckMode）：交互轴决定
/// Soft/Hard，策略轴只在非交互时细分（pi 二轮 M1：chat FullAccess 有人在环，不得 Hard）。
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
        Assert.True(AgentFactory.ShouldAssembleStopCheck(true, null, "session-1"));

    [Fact]
    public void RunIpc_DefaultPolicy_Assembles() =>
        // run IPC 与 chat 同为 Default（宿主在环）——同一判据行，不引入入口类型分支
        Assert.True(AgentFactory.ShouldAssembleStopCheck(true, null, "run-session"));

    [Fact]
    public void BareRun_Assembles_WithSwitchOn() =>
        // Step 2: 裸 run 从"不装配"改为装配——档位（Hard）由 ResolveStopCheckMode 决定
        Assert.True(AgentFactory.ShouldAssembleStopCheck(true, null, "run-session"));

    [Fact]
    public void BareRun_SwitchOff_DoesNotAssemble() =>
        Assert.False(AgentFactory.ShouldAssembleStopCheck(false, null, "run-session"));

    // ---- 档位矩阵（ResolveStopCheckMode）----

    [Theory]
    [InlineData(PermissionPolicy.Default)]
    [InlineData(PermissionPolicy.FullAccess)]
    public void Interactive_Chat_Always_Soft(PermissionPolicy policy) =>
        // pi 二轮 M1：chat 有人在终端，"停下等输入"是正确行为——即便 FullAccess 也不得 Hard
        Assert.Equal(StopCheckMode.Soft, AgentFactory.ResolveStopCheckMode(true, policy));

    [Fact]
    public void NonInteractive_Default_RunIpc_Soft() =>
        // run IPC：宿主在环，能接住"等输入"
        Assert.Equal(StopCheckMode.Soft, AgentFactory.ResolveStopCheckMode(false, PermissionPolicy.Default));

    [Fact]
    public void NonInteractive_FullAccess_BareRun_Hard() =>
        // 无人值守裸 run：没收"等输入"出口，block 达上限才放行
        Assert.Equal(StopCheckMode.Hard, AgentFactory.ResolveStopCheckMode(false, PermissionPolicy.FullAccess));

    [Fact]
    public void ProfileRun_FullAccessPlusOverride_DoesNotAssemble() =>
        Assert.False(AgentFactory.ShouldAssembleStopCheck(
            true, SubagentOverride(), "run-session"));

    [Fact]
    public void Subagent_InheritingDefaultPolicy_DoesNotAssemble() =>
        // chat 父的子代理经 template with 克隆 Default 策略——靠 AgentConfigOverride 排除
        Assert.False(AgentFactory.ShouldAssembleStopCheck(
            true, SubagentOverride(), "child-session"));

    [Fact]
    public void SwitchOff_NeverAssembles() =>
        Assert.False(AgentFactory.ShouldAssembleStopCheck(false, null, "session-1"));

    [Fact]
    public void NoSession_DoesNotAssemble() =>
        Assert.False(AgentFactory.ShouldAssembleStopCheck(true, null, null));

    [Fact]
    public void EmptySessionId_DoesNotAssemble() =>
        // pi 二轮 nit：IsNullOrEmpty 覆盖 null 与空串，空串行一并锁定
        Assert.False(AgentFactory.ShouldAssembleStopCheck(true, null, string.Empty));
}
