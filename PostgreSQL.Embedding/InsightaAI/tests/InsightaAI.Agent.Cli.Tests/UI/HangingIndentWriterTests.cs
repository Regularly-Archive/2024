using InsightaAI.Agent.Cli.UI;
using Spectre.Console.Testing;

namespace InsightaAI.Agent.Cli.Tests.UI;

/// <summary>
/// Regression tests for the system-injection rendering fix (2026-12-29): ChatRenderer composes
/// trusted [grey]...[/] tags around escaped content, but HangingIndentWriter.Write defaults to
/// IAnsiConsole.Write which never parses markup - the tags used to leak literally into the
/// terminal (observed on the inbox handoff injection in chat resume). These tests lock the
/// two-mode contract.
/// </summary>
public class HangingIndentWriterTests
{
    [Fact]
    public void Write_PlainDefault_KeepsBracketedTextLiteral()
    {
        var console = new TestConsole();
        var writer = new HangingIndentWriter(console, "[grey]\u25C7 [/]", "  ");

        writer.Write("[grey]body[/]");
        writer.EnsureLineBreak();

        // Plain output must not parse markup: the tags survive verbatim (payload safety -
        // model output may contain square brackets; a47504a lesson).
        Assert.Contains("[grey]body[/]", console.Output);
    }

    [Fact]
    public void Write_MarkupMode_ConsumesTrustedTags()
    {
        var console = new TestConsole();
        var writer = new HangingIndentWriter(console, "[grey]\u25C7 [/]", "  ");

        var body = Spectre.Console.Markup.Escape("payload with [brackets] and [[doubled]] plain");
        writer.Write($"[grey]{body}[/]", markup: true);
        writer.EnsureLineBreak();

        // Trusted tags are parsed into style codes, never printed literally; the escaped
        // payload brackets survive as literal characters.
        Assert.DoesNotContain("[grey]", console.Output);
        Assert.DoesNotContain("[/]", console.Output);
        Assert.Contains("[brackets]", console.Output);
        Assert.Contains("[[doubled]]", console.Output);
    }

    [Fact]
    public void Write_MarkupMode_KeepsContinuationIndentAcrossLines()
    {
        var console = new TestConsole();
        var writer = new HangingIndentWriter(console, "[grey]\u25C7 [/]", "  ");

        writer.Write($"[grey]{Spectre.Console.Markup.Escape("line1\nline2")}[/]", markup: true);
        writer.EnsureLineBreak();

        // The second line starts with the continuation indent even in markup mode.
        Assert.Contains($"\n  line2", console.Output);
    }
}
