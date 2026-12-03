using System.Text.Json;
using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using InsightaAI.Agent.Cli.Extensions;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Hooks;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.UI;

/// <summary>
/// Shared terminal visuals for tool-approval prompts. One implementation, two callers:
/// <see cref="Hooks.TerminalToolPermissionHook"/> (parent agent, no origin label) and
/// <see cref="TerminalSubagentChannel"/> (subagent passthrough, highlighted origin).
/// Extracted verbatim from TerminalToolPermissionHook so the subagent channel inherits diff
/// previews, truncation and i18n labels instead of growing a second approval UI.
/// </summary>
internal static class TerminalApprovalUi
{
    private const string PromptIndent = "  ";

    /// <summary>
    /// Renders the approval prompt and blocks for a decision.
    /// <paramref name="originLabel"/> prefixes the ◆ line for non-parent origins
    /// (e.g. "[subagent: reviewer]"); null for the parent's own tools.
    /// </summary>
    public static async Task<ToolHookResult> PromptForPermissionAsync(string toolName, string arguments, string? originLabel = null)
    {
        // Live（工具进度窗）与 SelectionPrompt 不能并行拥有终端：审批期间暂停进度 Live，
        // 决策结束后恢复（delegate 透传场景下 delegate 自己的 Live 正在刷新）。
        await LiveDisplayGate.PauseAsync();
        try
        {
            return await PromptCoreAsync(toolName, arguments, originLabel);
        }
        finally
        {
            await LiveDisplayGate.ResumeAsync();
        }
    }

    private static async Task<ToolHookResult> PromptCoreAsync(string toolName, string arguments, string? originLabel)
    {
        var origin = originLabel is null ? string.Empty : $"[dim][[{Markup.Escape(originLabel)}]][/] ";

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine(
            $"[yellow]◆[/] {origin}{CliStrings.Format("ToolPermissionWantsToUseFormat", $"[cyan]{Markup.Escape(toolName)}[/]")}");

        var displayArgs = arguments.TruncateToConsoleWidth(offset: 4);
        AnsiConsole.MarkupLine($"[dim]  ⎿ {Markup.Escape(displayArgs)}[/]");

        // 对 edit_file 工具显示 diff 预览
        if (toolName == "edit_file")
        {
            ShowEditDiff(arguments);
        }
        // 对 write_file 工具显示内容预览
        else if (toolName == "write_file")
        {
            ShowWritePreview(arguments);
        }

        AnsiConsole.WriteLine();

        var choice = AnsiConsole.Prompt(
            new SelectionPrompt<MenuChoice<ToolPermissionChoice>>()
                .Title($"{PromptIndent}{CliStrings.ToolPermissionProceedTitle}")
                .UseConverter(c => $"{PromptIndent}{c.Label}")
                .AddChoices([
                    new(ToolPermissionChoice.Allow, CliStrings.ToolPermissionAllow),
                    new(ToolPermissionChoice.AllowAlways, CliStrings.ToolPermissionAllowAlways),
                    new(ToolPermissionChoice.Reject, CliStrings.ToolPermissionReject)
                ]));

        return choice.Value switch
        {
            ToolPermissionChoice.Allow => ToolHookResult.Allow,
            ToolPermissionChoice.AllowAlways => ToolHookResult.AllowAlways,
            _ => ToolHookResult.Deny
        };
    }

    private enum ToolPermissionChoice
    {
        Allow,
        AllowAlways,
        Reject
    }

    /// <summary>
    /// 为 edit_file 工具显示 inline diff 预览
    /// </summary>
    private static void ShowEditDiff(string arguments)
    {
        try
        {
            var doc = JsonDocument.Parse(arguments);
            var root = doc.RootElement;

            if (!root.TryGetProperty("old_string", out var oldElement) ||
                !root.TryGetProperty("new_string", out var newElement) ||
                !root.TryGetProperty("file_path", out var filePathElement))
                return;

            var oldText = oldElement.GetString() ?? "";
            var newText = newElement.GetString() ?? "";
            var filePath = filePathElement.GetString() ?? "";

            ShowDiffPreview(filePath, oldText, newText);
        }
        catch
        {
            // JSON 解析失败时静默跳过
        }
    }

    /// <summary>
    /// 为 write_file 工具显示 inline diff 预览
    /// </summary>
    private static void ShowWritePreview(string arguments)
    {
        try
        {
            var doc = JsonDocument.Parse(arguments);
            var root = doc.RootElement;

            if (!root.TryGetProperty("file_path", out var filePathElement) ||
                !root.TryGetProperty("content", out var contentElement))
                return;

            var filePath = filePathElement.GetString() ?? "";
            var content = contentElement.GetString() ?? "";

            ShowDiffPreview(filePath, "", content);
        }
        catch
        {
            // JSON 解析失败时静默跳过
        }
    }

    /// <summary>
    /// 显示 inline diff 预览（与原 TerminalToolPermissionHook 逐字一致）
    /// </summary>
    private static void ShowDiffPreview(string filePath, string oldText, string newText)
    {
        var diffBuilder = new InlineDiffBuilder(new Differ());
        var diffModel = diffBuilder.BuildDiffModel(oldText, newText);

        // 统计变更行数
        var added = diffModel.Lines.Count(l => l.Type == ChangeType.Inserted);
        var removed = diffModel.Lines.Count(l => l.Type == ChangeType.Deleted);

        if (added == 0 && removed == 0)
            return;

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"[dim]File: {Markup.Escape(filePath)}[/]");
        AnsiConsole.MarkupLine($"[dim]Changes Preview: [green]+{added}[/] lines, [red]-{removed}[/] lines[/]");

        var panelLines = new List<Markup>();
        foreach (var line in diffModel.Lines)
        {
            var escaped = Markup.Escape(line.Text ?? "");
            var prefix = line.Type switch
            {
                ChangeType.Inserted => "[green]+",
                ChangeType.Deleted => "[red]-",
                _ => "[dim] "
            };
            panelLines.Add(new Markup($"{prefix}{escaped}[/]"));
        }

        var panelContent = new Rows(panelLines);
        var panel = new Panel(panelContent)
        {
            Border = BoxBorder.Square,
            BorderStyle = new Style(Color.Grey),
            Padding = new Padding(0, 0, 0, 0)
        };
        AnsiConsole.Write(panel);
    }
}
