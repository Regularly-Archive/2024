using Spectre.Console;

namespace InsightaAI.Agent.Cli.UI;

/// <summary>
/// Writes a prefixed first line and indents subsequent explicit lines without changing the
/// underlying message text. Terminal soft wrapping remains untouched so copied output does not
/// gain artificial hard line breaks.
/// </summary>
internal sealed class HangingIndentWriter(
    IAnsiConsole console,
    string prefixMarkup,
    string continuationIndent)
{
    private bool _pendingCarriageReturn;

    public bool HasStarted { get; private set; }

    public bool IsAtLineStart { get; private set; }

    public void EnsureStarted()
    {
        if (HasStarted)
        {
            return;
        }

        HasStarted = true;
        IsAtLineStart = false;
        console.Markup(prefixMarkup);
    }

    /// <summary>
    /// Writes text as plain output (default) or as Spectre markup. Plain is the safe default:
    /// model output and injected payloads may contain square brackets, and markup parsing would
    /// either consume or crash on them (a47504a lesson). Callers that build the string themselves
    /// with trusted tags around escaped content opt in via <paramref name="markup"/>.
    /// </summary>
    public void Write(string text, bool markup = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        EnsureStarted();
        var output = new System.Text.StringBuilder(text.Length + continuationIndent.Length);

        foreach (var character in text)
        {
            if (_pendingCarriageReturn)
            {
                AppendLineBreak(output);
                _pendingCarriageReturn = false;
                if (character == '\n')
                {
                    continue;
                }
            }

            if (character == '\r')
            {
                _pendingCarriageReturn = true;
                continue;
            }

            if (character == '\n')
            {
                AppendLineBreak(output);
                continue;
            }

            if (IsAtLineStart)
            {
                output.Append(continuationIndent);
                IsAtLineStart = false;
            }

            output.Append(character);
        }

        if (output.Length > 0)
        {
            if (markup)
            {
                console.Markup(output.ToString());
            }
            else
            {
                console.Write(output.ToString());
            }
        }
    }

    public void EnsureLineBreak()
    {
        if (_pendingCarriageReturn)
        {
            WriteLineBreak();
            _pendingCarriageReturn = false;
        }

        if (HasStarted && !IsAtLineStart)
        {
            WriteLineBreak();
        }
    }

    public void Reset()
    {
        _pendingCarriageReturn = false;
        HasStarted = false;
        IsAtLineStart = false;
    }

    private void WriteLineBreak()
    {
        console.WriteLine();
        IsAtLineStart = true;
    }

    private void AppendLineBreak(System.Text.StringBuilder output)
    {
        output.Append(Environment.NewLine);
        IsAtLineStart = true;
    }
}
