using System.Text.Json;
using System.Text.Json.Nodes;
using InsightaAI.Agent.Models;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Apps.Run;

/// <summary>
/// Writes the stable stdout contract for <c>insighta run</c>. One JSON object per line; no
/// human-facing output is written to stdout, so piped consumers can parse it safely.
/// </summary>
public sealed class RunJsonlWriter(TextWriter output)
{
    public const int ProtocolVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private int _sequence;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>
    /// Raised when stdout breaks (host death closes the pipe read end) or the writer
    /// target is disposed: the transport is gone and no further frame can ever reach
    /// the host. RunApplication observes this to cancel the run instead of hanging on
    /// the next write (#51). Raised at most once, synchronously while the write
    /// semaphore is held (pi review N3): handlers must not block and must NOT write
    /// to this writer — re-entry would deadlock the semaphore. A throwing handler
    /// surfaces as AggregateException from Cancel() and would mask the original
    /// IOException; keep handlers trivial (e.g. cts.Cancel).
    /// </summary>
    public event Action? HostLost;
    private int _hostLostRaised;

    private void RaiseHostLost()
    {
        if (Interlocked.Exchange(ref _hostLostRaised, 1) == 0)
            HostLost?.Invoke();
    }

    public async ValueTask RunStartedAsync(
        string sessionId,
        string model,
        string? provider,
        string thinking,
        string? profileId,
        DateTime createdAt,
        string? title = null,
        CancellationToken cancellationToken = default)
    {
        var envelope = CreateEnvelope("run.started");
        envelope["sessionId"] = sessionId;
        envelope["model"] = model;
        // Provider of the effective primary model + effective reasoning preference
        // (camelCase: default/fast/off/balance/deep), so the host UI can sync its
        // controls right after the run starts and mirror them on the next run.
        envelope["provider"] = provider;
        envelope["thinking"] = thinking;
        envelope["profileId"] = profileId;
        // Session card data for the host UI: creation time survives resume (envelope
        // timestamp is the current run's start, not the session's), null title for
        // fresh runs (no title yet).
        envelope["createdAt"] = createdAt.ToUniversalTime().ToString("O");
        envelope["title"] = title;
        await WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask AgentEventAsync(
        AgentEvent agentEvent,
        CancellationToken cancellationToken = default)
    {
        var envelope = CreateEnvelope("agent.event");
        envelope["event"] = JsonSerializer.SerializeToNode(agentEvent, JsonOptions);
        await WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RunCompletedAsync(
        string? sessionId,
        AgentResult? result,
        int exitCode,
        CancellationToken cancellationToken = default)
    {
        // Wire mapping (writer-level table, see RunJsonlWriterTests):
        //   Completed  -> run.completed
        //   Aborted    -> run.cancelled
        //   null + exit 130 -> run.cancelled  (host-death cancellation, #51: the turn
        //     never completed, so there is no AgentResult to read the status from; the
        //     exit code is the only carrier of the cancellation signal)
        //   anything else   -> run.failed    (type and status must always agree, so the
        //     null+130 mirror is scoped to the genuinely-null case only)
        var type = (result?.Status, exitCode) switch
        {
            (AgentStatus.Completed, _) => "run.completed",
            (AgentStatus.Aborted, _) => "run.cancelled",
            (null, ExitCodes.Cancelled) => "run.cancelled",
            _ => "run.failed"
        };
        var envelope = CreateEnvelope(type);
        envelope["sessionId"] = sessionId;
        envelope["exitCode"] = exitCode;

        if (result is not null)
        {
            envelope["status"] = result.Status.ToString().ToLowerInvariant();
            envelope["result"] = JsonSerializer.SerializeToNode(result, JsonOptions);
        }
        else
        {
            envelope["status"] = exitCode == ExitCodes.Cancelled ? "aborted" : "failed";
            envelope["output"] = null;
            envelope["rounds"] = 0;
            envelope["durationMs"] = 0L;
            envelope["usage"] = null;
            envelope["context"] = null;
            envelope["error"] = null;
        }

        await WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RunFailedAsync(
        string? sessionId,
        string error,
        int exitCode,
        CancellationToken cancellationToken = default)
    {
        var envelope = CreateEnvelope("run.failed");
        envelope["sessionId"] = sessionId;
        envelope["status"] = "failed";
        envelope["exitCode"] = exitCode;
        envelope["error"] = error;
        await WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    private JsonObject CreateEnvelope(string type)
    {
        return new JsonObject
        {
            ["protocol"] = ProtocolVersion,
            // Placeholder keeps the wire field order stable; the real value is assigned
            // in WriteAsync under the write lock (see the ordering note there).
            ["sequence"] = 0,
            ["type"] = type,
            ["timestamp"] = DateTime.UtcNow.ToString("O")
        };
    }

    /// <summary>
    /// Emits a tool-approval request for IPC permission runs. The host answers on stdin with
    /// <c>{"type":"permission.response","id":...,"decision":"allow|allowAlways|deny"}</c>.
    /// Shares the output stream (and its write lock) with protocol events.
    /// <paramref name="source"/> / <paramref name="invocationId"/> identify subagent-originated
    /// requests (subagent-approval-policy-design.md §5); null omits the fields, so main-agent
    /// frames stay byte-identical and old hosts ignore unknown fields.
    /// </summary>
    public async ValueTask PermissionRequestAsync(
        string requestId,
        string toolName,
        string arguments,
        string? source = null,
        string? invocationId = null,
        CancellationToken cancellationToken = default)
    {
        var envelope = CreateEnvelope("permission.request");
        envelope["id"] = requestId;
        envelope["tool"] = toolName;
        envelope["arguments"] = arguments;
        if (source is not null)
            envelope["source"] = source;
        if (invocationId is not null)
            envelope["invocationId"] = invocationId;
        await WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Emits a user-interaction request for IPC permission runs. The host answers on stdin with
    /// <c>{"type":"ask.response","id":...,"answer":"..."}</c> (for multiple select the host joins
    /// its selections into the single <c>answer</c> string). Shares the output stream
    /// (and its write lock) with protocol events.
    /// <paramref name="source"/> / <paramref name="invocationId"/>: same subagent tagging as
    /// <see cref="PermissionRequestAsync"/>.
    /// </summary>
    public async ValueTask AskRequestAsync(
        string requestId,
        string question,
        IReadOnlyList<string>? choices,
        bool multipleSelect,
        string? source = null,
        string? invocationId = null,
        CancellationToken cancellationToken = default)
    {
        var envelope = CreateEnvelope("ask.request");
        envelope["id"] = requestId;
        envelope["question"] = question;
        envelope["choices"] = choices is null ? null : JsonArrayFrom(choices);
        envelope["multipleSelect"] = multipleSelect;
        if (source is not null)
            envelope["source"] = source;
        if (invocationId is not null)
            envelope["invocationId"] = invocationId;
        await WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    private static JsonArray? JsonArrayFrom(IReadOnlyList<string> values) =>
        values.Count == 0 ? null : new JsonArray(values.Select(value => (JsonValue)value!).ToArray());

    private async ValueTask WriteAsync(JsonObject envelope, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Sequence assignment shares the write lock with emission: concurrent emitters
            // (parent tool frames + subagent passthrough approvals) produce gap-free,
            // monotonically increasing sequence numbers in stream order. Assigning outside
            // the lock (the old CreateEnvelope path) let a later-numbered frame overtake an
            // earlier one between increment and write.
            envelope["sequence"] = ++_sequence;
            await output.WriteLineAsync(JsonSerializer.Serialize(envelope)).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // Host death closed the pipe read end (broken pipe) or disposed the target:
            // signal so the run cancels instead of blocking forever on the next write (#51).
            // The original exception still propagates to the current caller.
            RaiseHostLost();
            throw;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static JsonSerializerOptions CreateJsonOptions() => new(JsonSerializerDefaults.Web)
    {
        // TodoStatusJsonConverter 必须排在 JsonStringEnumConverter 之前：options 列表内
        // 先注册者先认领，TodoStatus 才会写协议 snake_case（in_progress）而非 camelCase
        //（inProgress）——desktop extractTodos 只认协议串，camelCase 会整条丢 in_progress 行。
        Converters =
        {
            new InsightaAI.Agent.Storage.Todos.TodoStatusJsonConverter(),
            new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase),
        }
    };
}

public static class ExitCodes
{
    public const int Success = 0;
    public const int Failed = 1;
    public const int Cancelled = 130;
}
