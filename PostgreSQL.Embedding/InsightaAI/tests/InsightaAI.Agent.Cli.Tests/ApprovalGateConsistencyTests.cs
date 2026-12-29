using InsightaAI.Agent.Cli.Apps.Chat;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Inbox;
using InsightaAI.Agent.Security;
using InsightaAI.Agent.Tools;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// 审批豁免与安全底线的不变量测试（pi 二轮 review：锁"集合不相交"这个安全属性本身，
/// 而非代码形状）。放行档/协议豁免与 deny_list floor 必须不相交——豁免只跳过"需要审批"
/// 判断，SecurityPolicyHook 作为独立 hook 照常评估；结构保证在 hook 链，豁免谓词不得
/// 吞掉 floor 工具。谁往任何一侧加了相交项，这里先红。
/// </summary>
public sealed class ApprovalGateConsistencyTests
{
    [Fact]
    public void AgentOwnTools_NeverIntersectDenyFloorTargetTools()
    {
        // SecurityPolicyHook.TargetTools 是 deny_list 的工具作用域（当前 ["bash"]，
        // deny_list 仅对 bash 生效）。放行档成员被它评估是"集合巧合"维持的安全——
        // 此测试把巧合升级为契约。
        var floorTargets = new SecurityPolicyHook([]).TargetTools ?? [];
        var exempted = AgentOwnToolNames.All;

        Assert.True(floorTargets.Count > 0, "deny floor must gate at least one tool domain");

        var intersection = exempted.Intersect(floorTargets, StringComparer.Ordinal).ToArray();
        Assert.Empty(intersection);
    }

    [Fact]
    public void ExemptTools_NeverInTerminalApprovalList()
    {
        // chat 终端审批名单刻意不含放行档与 ask_user（by omission）。此测试把 omission
        // 升级为契约：名单未来扩列时不得吸收豁免工具，否则审批套娃/放行档失效。
        var exempted = AgentOwnToolNames.All
            .Concat([AskUserTool.ToolName])
            .ToArray();

        var intersection = exempted
            .Intersect(ChatApplication.TerminalApprovalTools, StringComparer.Ordinal)
            .ToArray();
        Assert.Empty(intersection);
    }

    [Theory]
    [InlineData("whereami")]
    [InlineData("search_memory")]
    [InlineData("write_todo")]
    [InlineData("ask_user")]
    [InlineData("read_memory")] // 不存在的工具：豁免谓词对未知名单保持 Allow=false
    public void IsApprovalExempt_ExactlyMatchesExpectation(string toolName)
    {
        var expected = toolName != "read_memory";
        Assert.Equal(expected, ApprovalGateExemptions.IsApprovalExempt(toolName));
    }

    [Fact]
    public void SessionSend_IsNotApprovalExempt()
    {
        // session_send 曾自带 in-tool ask 确认（工具私有第二套审批）；权限化后
        // 发送审批归权限 gate 所有。锁死它不进豁免档——谁放它进来这里先红。
        Assert.False(ApprovalGateExemptions.IsApprovalExempt(SessionSendTool.ToolName));
    }
}
