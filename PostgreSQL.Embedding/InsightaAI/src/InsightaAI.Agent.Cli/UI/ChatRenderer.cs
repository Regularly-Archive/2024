using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Services.Inbox;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Stop;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.UI;

/// <summary>
/// 聊天界面渲染器 - 处理欢迎信息、历史消息、用户输入等
/// </summary>
public class ChatRenderer
{
    private const string RoleUser = "user";
    private const string RoleAssistant = "assistant";
    private const string SourceSystemInjection = "system_injection";

    /// <summary>
    /// 显示欢迎信息。thinking 为归一化档位（default/fast/off/balance/deep），
    /// 以 model/thinking 形式展示，让会话生效档位在 chat 内可观察。
    /// </summary>
    public void ShowWelcome(string provider, string model, string thinking, string sessionId, int toolCount, int skillCount = 0)
    {
        Terminal.Clear();
        AnsiConsole.Write(new FigletText("InsightaAI").Color(Color.Blue));
        AnsiConsole.MarkupLine($"[white]{Markup.Escape(CliStrings.Format("ChatWelcomeProviderModelFormat", provider, $"{model}/{thinking}"))}[/]");
        AnsiConsole.MarkupLine($"[white]{Markup.Escape(CliStrings.Format("ChatWelcomeSessionIdFormat", sessionId))}[/]");
        AnsiConsole.MarkupLine($"[white]{CliStrings.Format("ChatWelcomeToolsSkillsFormat", toolCount, skillCount)}[/]");
        AnsiConsole.MarkupLine($"[white]{CliStrings.ChatWelcomeExitHint}[/]");
        AnsiConsole.MarkupLine($"[white]{CliStrings.ChatWelcomeClearHint}[/]");
        AnsiConsole.MarkupLine($"[white]{CliStrings.ChatWelcomeInputHint}[/]");
        AnsiConsole.WriteLine();
    }

    /// <summary>
    /// 显示历史消息
    /// </summary>
    public void ShowHistory(IEnumerable<MessageRecord> messages)
    {
        foreach (var msg in messages)
        {
            ShowMessage(msg);
        }
    }

    /// <summary>
    /// 显示单条消息
    /// </summary>
    public void ShowMessage(MessageRecord message)
    {
        var text = message.Content.OfType<TextContent>().FirstOrDefault()?.Text ?? "";
        if (string.IsNullOrEmpty(text)) return;

        // 系统注入（stop 轻推等）绝不渲染成用户气泡（stop-decision-design.md §4.6）：
        // 灰色 ◇ 行 + 剥离 reminder 标签，与桌面 system note 形态对齐。
        if (message.Source == SourceSystemInjection)
        {
            AnsiConsole.WriteLine();
            var writer = new HangingIndentWriter(AnsiConsole.Console, "[grey]◇ [/]", "  ");
            // Handoff injections carry structured details (InboxHandoffDetail): render the
            // friendly desktop-aligned label instead of the raw LLM-facing payload. Other
            // injections (stop nudges) keep the stripped full text. Trusted tags around
            // escaped content -> opt into markup so the body renders grey; plain Write
            // would print the tags literally (IAnsiConsole.Write never parses markup).
            var detail = InboxHandoffDetail.TryFrom(message.Details);
            var body = detail?.FormatLabel() ?? StripReminderTags(text);
            writer.Write($"[grey]{Markup.Escape(body)}[/]", markup: true);
            writer.EnsureLineBreak();
            AnsiConsole.WriteLine();
            return;
        }

        if (message.Role == RoleUser)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.Markup("[bold green]> [/]");
            Console.WriteLine(text);
            AnsiConsole.WriteLine();
        }
        else if (message.Role == RoleAssistant)
        {
            AnsiConsole.WriteLine();
            var writer = new HangingIndentWriter(AnsiConsole.Console, "[white]● [/]", "  ");
            writer.Write(text);
            writer.EnsureLineBreak();
            AnsiConsole.WriteLine();
        }
    }

    private static string StripReminderTags(string text) => text
        .Replace(StopDecisionPipeline.ReminderOpenTag + "\n", string.Empty, StringComparison.Ordinal)
        .Replace("\n" + StopDecisionPipeline.ReminderCloseTag, string.Empty, StringComparison.Ordinal)
        .Trim();

    /// <summary>
    /// 提示用户输入（支持多行：粘贴换行不会触发提交，Shift+Enter 手动换行，Enter 发送）
    /// </summary>
    public string? PromptUser(IReadOnlyList<SlashCommand>? slashCommands = null)
    {
        AnsiConsole.WriteLine();

        // git bash（mintty 经 winpty）下 Console.ReadKey 逐键读取会把 UTF-8
        // 中文拆成单字节按键事件导致乱码，因此回退到整行读取；其余终端
        // （Windows Terminal / ConHost / Linux）使用多行输入组件。
        if (Terminal.IsGitBash)
        {
            return AnsiConsole.Prompt(
                new TextPrompt<string>("[bold green]>[/]")
                    .AllowEmpty());
        }

        return new MultiLineTextPrompt(slashCommands).Show(AnsiConsole.Console);
    }

    /// <summary>
    /// 显示错误信息。message 按纯文本渲染（自动转义 Spectre markup），
    /// 因此异常消息、用户输入等任意内容都不会触发 markup tokenizer 异常。
    /// </summary>
    public void ShowError(string message)
    {
        AnsiConsole.MarkupLine($"[red]{CliStrings.ErrorPrefix}: {Markup.Escape(message)}[/]");
    }

    /// <summary>
    /// 显示提示信息（纯文本，自动转义 markup）
    /// </summary>
    public void ShowInfo(string message)
    {
        AnsiConsole.MarkupLine($"[white]{Markup.Escape(message)}[/]");
    }

    /// <summary>
    /// 显示警告信息（纯文本，自动转义 markup）
    /// </summary>
    public void ShowWarning(string message)
    {
        AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(message)}[/]");
    }

    /// <summary>
    /// 显示成功信息（纯文本，自动转义 markup）
    /// </summary>
    public void ShowSuccess(string message)
    {
        AnsiConsole.MarkupLine($"[green]{Markup.Escape(message)}[/]");
    }

    /// <summary>
    /// 显示已构造好的 Spectre markup（调用方自行负责转义动态内容）。
    /// 仅用于需要局部着色等 ShowInfo 等纯文本方法无法表达的场合。
    /// </summary>
    public void ShowMarkup(string markup)
    {
        AnsiConsole.MarkupLine(markup);
    }

    /// <summary>
    /// 显示会话列表
    /// </summary>
    public void ShowSessions(
        IReadOnlyList<SessionRecord> sessions,
        int pageNumber = 1,
        bool interactive = false,
        bool reachedEnd = false)
    {
        if (interactive)
        {
            Terminal.Clear();
        }

        if (sessions.Count == 0)
        {
            AnsiConsole.MarkupLine($"[grey]{CliStrings.SessionListEmpty}[/]");
            return;
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn(CliStrings.SessionListFieldId)
            .AddColumn(CliStrings.SessionListFieldTitle)
            .AddColumn(CliStrings.SessionListFieldProvider)
            .AddColumn(CliStrings.SessionListFieldModel)
            .AddColumn(CliStrings.SessionListFieldMessages)
            .AddColumn(CliStrings.SessionListFieldCreatedAt);

        foreach (var s in sessions)
        {
            table.AddRow(
                s.Id,
                Markup.Escape(s.Title ?? "-"),
                s.Provider,
                s.Model,
                s.MessageCount.ToString(),
                s.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        }

        AnsiConsole.Write(table);
        if (interactive)
        {
            var previous = pageNumber > 1
                ? $"[blue]↑ {CliStrings.SessionListPrevious}[/]"
                : $"[grey]↑ {CliStrings.SessionListPrevious}[/]";
            var next = reachedEnd
                ? $"[grey]↓ {CliStrings.SessionListNext}[/]"
                : $"[blue]↓ {CliStrings.SessionListNext}[/]";
            var page = CliStrings.Format("SessionListPageFormat", pageNumber);
            AnsiConsole.MarkupLine($"[grey]{page}[/]  {previous}  {next}  [blue]Q {CliStrings.SessionListQuit}[/]");
        }
        AnsiConsole.MarkupLine($"[grey]{CliStrings.SessionListContinueHint}[/]");
    }
}
