using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Extensions;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Tools;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.UI;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Hooks;

/// <summary>
/// 工具权限确认钩子 - 在工具执行前向用户征求同意
/// </summary>
public class TerminalToolPermissionHook : IToolHook
{
    private const string PromptIndent = "  ";
    private readonly List<string>? _targetTools;

    /// <summary>
    /// 创建工具权限确认钩子
    /// </summary>
    /// <param name="targetTools">需要确认的工具列表，为空则对所有工具生效</param>
    public TerminalToolPermissionHook(params string[]? targetTools)
    {
        _targetTools = targetTools?.Length > 0 ? [.. targetTools] : null;
    }

    public IReadOnlyList<string>? TargetTools => _targetTools;

    public async Task<ToolHookResult> OnBeforeExecutionAsync(
        string toolName,
        string arguments,
        ToolExecutionContext context)
    {
        // Defense-in-depth: the terminal approval list deliberately omits the default-allow
        // tier and ask_user, but that safety is "by omission" — one edit to the list would
        // silently start gating them. The shared guard keeps the invariant local to the hook.
        if (ApprovalGateExemptions.IsApprovalExempt(toolName))
        {
            return ToolHookResult.Allow;
        }

        // 渲染/决策收敛到 TerminalApprovalUi（D5=b）：与子代理透传共用同一审批 UI，
        // 父会话无 origin 前缀。审批 UI 内部经 LiveDisplayGate 暂停/恢复进度 Live。
        return await TerminalApprovalUi.PromptForPermissionAsync(toolName, arguments);
    }

    public Task OnAfterExecutionAsync(
        string toolName,
        ToolResult result,
        ToolExecutionContext context)
    {
        // 可以在这里添加执行后的逻辑，比如日志记录
        return Task.CompletedTask;
    }
}
