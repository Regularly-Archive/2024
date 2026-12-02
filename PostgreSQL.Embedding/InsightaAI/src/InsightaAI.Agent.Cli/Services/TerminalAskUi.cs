using InsightaAI.Agent.Cli.Localization;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Services;

/// <summary>
/// Shared terminal visuals for ask_user-style questions. Callers: chat's own
/// AskUserTool (parent, no origin label) and <see cref="TerminalSubagentChannel"/>
/// (subagent passthrough, highlighted origin). Extracted verbatim from
/// ChatApplication.PromptForUserAnswer.
/// </summary>
internal static class TerminalAskUi
{
    /// <summary>
    /// Renders the question + selection prompt and returns the answer.
    /// <paramref name="originLabel"/> prefixes the question line for non-parent
    /// origins (e.g. "[subagent: researcher]"); null for the parent's own asks.
    /// </summary>
    public static async Task<string> AskAsync(
        string question, string[]? choices, bool multipleSelect, string? originLabel = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // ask UI 与审批 UI 同一终端约束：ask 期间暂停进度 Live，应答后恢复。
        await LiveDisplayGate.PauseAsync();
        try
        {
            return await AskCoreAsync(question, choices, multipleSelect, originLabel);
        }
        finally
        {
            await LiveDisplayGate.ResumeAsync();
        }
    }

    private static async Task<string> AskCoreAsync(
        string question, string[]? choices, bool multipleSelect, string? originLabel)
    {
        var origin = originLabel is null ? string.Empty : $"[dim][[{Markup.Escape(originLabel)}]][/] ";
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"[yellow]◆[/] {origin}{CliStrings.Format("ChatAskUserPromptFormat", Markup.Escape(question))}");
        AnsiConsole.WriteLine();

        // 如果没有提供选项，默认使用 Yes/No；过滤空选项（子代理模型可能传空串，SelectionPrompt 会渲染空行）
        var options = choices is { Length: > 0 }
            ? choices.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().ToArray()
            : [CliStrings.ChatAskUserYes, CliStrings.ChatAskUserNo];
        if (options.Length == 0)
            options = [CliStrings.ChatAskUserYes, CliStrings.ChatAskUserNo];

        if (multipleSelect)
        {
            var selected = AnsiConsole.Prompt(
                new MultiSelectionPrompt<string>()
                    .Title($"  {CliStrings.ChatAskUserMultiSelectTitle}")
                    .UseConverter(option => $"  {option}")
                    .NotRequired()
                    .AddChoices(options));

            return selected.Count > 0 ? string.Join(", ", selected) : CliStrings.ChatAskUserNoSelection;
        }

        var answer = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title($"  {CliStrings.ChatAskUserSelectTitle}")
                .UseConverter(option => $"  {option}")
                .AddChoices(options));

        return answer;
    }
}
