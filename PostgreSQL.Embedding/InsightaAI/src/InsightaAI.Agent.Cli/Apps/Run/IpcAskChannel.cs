using System.Text.Json;
using InsightaAI.Agent.Abstractions;

namespace InsightaAI.Agent.Cli.Apps.Run;

/// <summary>
/// stdin/stdout round-trip channel backing the IPC-mode <c>ask_user</c> tool.
/// Each question is written to the run's JSONL stream as an <c>ask.request</c>
/// line; the host answers on stdin with <c>ask.response</c>, fed back through
/// <see cref="TryCompleteLine"/>.
/// </summary>
/// <remarks>
/// The handler suspends on a <see cref="TaskCompletionSource{TResult}"/> until
/// the host answers. Unlike <see cref="IpcPermissionHook"/> (which fails closed
/// to Deny), an unanswered ask degrades gracefully: timeout and cancellation
/// complete with an explanatory note so the agent can continue without input.
/// </remarks>
public sealed class IpcAskChannel
{
    private const int MaxQuestionPreviewLength = 2048;

    /// <summary>Text returned to the model when no host answer ever arrives.</summary>
    public const string UnansweredNote =
        "[No user answer received: the host did not respond (timeout or disconnect). " +
        "Continue with your best judgment and state the assumption you made.]";

    private readonly RunJsonlWriter _writer;
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<string>> _pending = new(StringComparer.Ordinal);

    public IpcAskChannel(RunJsonlWriter writer, TimeSpan timeout)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _timeout = timeout;
    }

    /// <summary>Handler signature compatible with <c>AskUserTool</c> (main-agent path, untagged).</summary>
    public Task<string> AskAsync(string question, string[]? choices, bool multipleSelect)
        => AskAsync(question, choices, multipleSelect, source: null, invocationId: null, runToken: CancellationToken.None);

    /// <summary>
    /// Source-aware ask (subagent-approval-policy-design.md §3.4). Subagent frames carry
    /// <c>subagent:&lt;definitionId&gt;</c> + invocationId; responses route by id through the
    /// same pending dictionary, so stdin routing and <see cref="CancelAll"/> are unchanged.
    /// </summary>
    /// <param name="runToken">Run-level cancellation (#51): a cancelled run completes with
    /// the unanswered note immediately instead of waiting out the timeout.</param>
    public async Task<string> AskAsync(
        string question, string[]? choices, bool multipleSelect, string? source = null, string? invocationId = null,
        CancellationToken runToken = default)
    {
        var id = Guid.NewGuid().ToString("N");
        var trimmed = question.Length <= MaxQuestionPreviewLength
            ? question
            : question[..MaxQuestionPreviewLength];

        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pending[id] = pending;
        }

        try
        {
            await _writer.AskRequestAsync(id, trimmed, choices, multipleSelect, source, invocationId).ConfigureAwait(false);
        }
        catch
        {
            // pi review N2: a failed frame write must not orphan the pending entry —
            // #51 makes write failures routine (host death). Rethrow after cleanup.
            lock (_gate)
            {
                _pending.Remove(id);
            }
            throw;
        }

        var completed = await Task.WhenAny(pending.Task, Task.Delay(_timeout, runToken)).ConfigureAwait(false);
        lock (_gate)
        {
            _pending.Remove(id);
        }

        return completed == pending.Task ? pending.Task.Result : UnansweredNote;
    }

    /// <summary>
    /// Feeds one stdin line. Returns <see langword="true"/> when the line was an
    /// <c>ask.response</c> envelope (whether or not it matched a pending request);
    /// <see langword="false"/> for anything else, leaving it for other channels.
    /// </summary>
    public bool TryCompleteLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        string? id;
        string answer;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var type) || !type.ValueEquals("ask.response"))
            {
                return false;
            }

            id = root.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            answer = root.TryGetProperty("answer", out var answerElement)
                ? answerElement.GetString() ?? string.Empty
                : string.Empty;
            if (id is null)
            {
                return true; // Well-formed envelope, unusable payload: swallow it.
            }
        }
        catch (JsonException)
        {
            return false; // Not JSON: let other channels try.
        }

        TaskCompletionSource<string>? pending;
        lock (_gate)
        {
            _pending.Remove(id, out pending);
        }

        pending?.TrySetResult(answer);
        return true;
    }

    /// <summary>Completes every pending ask with the unanswered note. Used on cancellation and host EOF.</summary>
    public void CancelAll()
    {
        TaskCompletionSource<string>[] pending;
        lock (_gate)
        {
            pending = _pending.Values.ToArray();
            _pending.Clear();
        }

        foreach (var source in pending)
        {
            source.TrySetResult(UnansweredNote);
        }
    }
}
