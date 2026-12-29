
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Common;
using InsightaAI.Agent.Prompts;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace InsightaAI.Agent.Cli.Services.Inbox;

/// <summary>Windows Inbox store for passive handoffs and host-published completion notifications.</summary>
public sealed class HandoffInbox : ILocalInbox
{
    private static readonly string[] Types = ["handoff", "subagent"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // Web defaults still use camelCase. Reads require the exact wire property names.
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);
    // Static so System.Text.Json can cache the projection metadata per options instance.
    private static readonly JsonSerializerOptions ProjectionJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private readonly ISessionManager _sessions;
    private readonly string _root;
    private readonly TimeProvider _clock;
    private readonly ILogger<HandoffInbox> _logger;

    public HandoffInbox(ISessionManager sessions, string? root = null, TimeProvider? clock = null,
        ILogger<HandoffInbox>? logger = null)
    {
        _sessions = sessions;
        _root = Path.GetFullPath(root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".insighta", "inbox"));
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<HandoffInbox>.Instance;
    }

    public static bool IsSupported => OperatingSystem.IsWindows();

    public IInboxSessionLock AcquireSession(string sessionId) =>
        InboxEnvelope.IsKernelId(sessionId)
            ? Acquire("session", sessionId)
            : throw new ArgumentException("Invalid session id.", nameof(sessionId));

    public Task<string> SendAsync(InboxEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (envelope.Type != "handoff" ||
            (envelope.Delivery != InboxEnvelope.DeliveryPassive && envelope.Delivery != InboxEnvelope.DeliveryActive))
            throw new ArgumentException(
                "SendAsync only publishes handoff envelopes with passive or active delivery; " +
                "subagent completion notifications go through NotifyParentAsync.");
        if (envelope.From.Id == envelope.To.Endpoint)
            throw new ArgumentException("The handoff target must be a different session.");
        return PublishAsync(envelope, cancellationToken);
    }

    // Test convenience: construction knowledge lives on the envelope factory,
    // this overload keeps the protocol tests compact.
    internal Task<string> SendAsync(string senderId, string targetId, string summary, string? body = null,
        string? contextId = null, string? replyTo = null, string? referencePath = null,
        string? id = null, CancellationToken cancellationToken = default)
        => SendAsync(InboxEnvelope.Handoff(senderId, targetId, summary, body, contextId, replyTo,
            referencePath, id, _clock.GetUtcNow()), cancellationToken);

    public async Task<string?> NotifyParentAsync(string parentId, string childId, string invocationId,
        string adapterKey, string status, CancellationToken cancellationToken = default)
    {
        var id = UlidGenerator.NewId();
        var envelope = InboxEnvelope.SubagentNotification(parentId, childId, id, invocationId,
            adapterKey, status, _clock.GetUtcNow());
        // This entry is used by the dispatcher bridge after a real invocation. Keep raw
        // output on the regular delegate result path, where the tool redaction pipeline runs.
        return await PublishAsync(envelope, cancellationToken);
    }

    private async Task<string> PublishAsync(InboxEnvelope envelope, CancellationToken cancellationToken)
    {
        if (!envelope.IsValid(envelope.Id, envelope.Type))
            throw new ArgumentException("Invalid Inbox message. Check the IDs, reference path and text limits.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, Json);
        if (bytes.Length > InboxEnvelope.MaxBytes)
            throw new ArgumentException("Inbox envelope exceeds 64 KiB.");

        cancellationToken.ThrowIfCancellationRequested();
        using var targetLock = await AcquireShortAsync("target", envelope.To.Endpoint, cancellationToken);
        using var idLock = await AcquireShortAsync("id", envelope.Id, cancellationToken);
        if (HasPublished(envelope.Id))
            return envelope.Id;

        // R-3 ratified the short SQLite reads under the locks. DeleteSessionAsync shares
        // the target lock, so the existence check and publication cannot race deletion.
        if (await _sessions.GetMainSessionAsync(envelope.To.Endpoint) == null)
            throw new InvalidOperationException("Inbox target is not an existing main session.");
        if (envelope.Type == "handoff" && await _sessions.GetSessionAsync(envelope.From.Id) == null)
            throw new InvalidOperationException("Inbox sender session was not found.");

        var endpoint = Path.Combine(_root, envelope.To.Endpoint);
        if (Directory.Exists(endpoint))
            EnsureRegular(endpoint);
        if (TypeDirectories(endpoint).SelectMany(Files).Count(IsQueued) >= 32)
            throw new InvalidOperationException("The target inbox already has 32 queued messages.");

        var directory = EnsureRegularDirectory(Path.Combine(endpoint, envelope.Type));
        var path = InboxFileName.Pending(directory, envelope.Id);
        var tmp = InboxFileName.NewTmp(path, _clock.GetUtcNow().ToUnixTimeMilliseconds(), Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tmp, path);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return envelope.Id;
    }

    /// <summary>The caller holds the session write lock from before the first history load.</summary>
    public async Task<int> ReceiveAsync(string sessionId, CancellationToken cancellationToken, bool reconcileOnly = false)
    {
        if (!InboxEnvelope.IsKernelId(sessionId))
            throw new ArgumentException("Invalid session id.", nameof(sessionId));
        var endpoint = Path.Combine(_root, sessionId);
        if (!Directory.Exists(endpoint))
            return 0;
        EnsureRegular(endpoint);

        var history = await _sessions.GetMessagesAsync(sessionId);
        // A reserved Message.Id is sufficient evidence even if its Source was lost.
        // Fault-safety first: match against the full history, not only injected
        // messages. A receipt whose Message.Id already appears in the history is
        // delivered, even when the Source marker is missing from an older record;
        // narrowing the match risks a genuine duplicate delivery on resume.
        var historyIds = history.Select(message => message.Id).ToHashSet(StringComparer.Ordinal);
        var received = 0;
        foreach (var directory in TypeDirectories(endpoint))
        {
            var type = Path.GetFileName(directory);
            // The verdict depends only on (sessionId, type) and config.json is read
            // best-effort without locks: one read per directory pass instead of one
            // per queued envelope.
            var verdict = GetInbound(sessionId, type);
            foreach (var candidate in Files(directory).Where(IsQueued).Order(StringComparer.Ordinal).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(candidate);
                var id = InboxFileName.ExtractId(name);
                using var idLock = TryAcquire("id", id);
                if (idLock == null || !File.Exists(candidate))
                    continue;
                var pending = InboxFileName.Pending(directory, id);
                var receiptPath = InboxFileName.ReceiptOf(pending);
                var (receipt, malformed) = ReadReceipt(receiptPath, id, sessionId);
                if (malformed)
                    throw new IOException($"Invalid Inbox receipt '{receiptPath}'. The message is held for recovery. " +
                        "Close the session and back up the receipt, envelope and message history. " +
                        "Restore a known-good receipt and verify its Message.Id in the history before resuming. " +
                        "Deleting the receipt can cause duplicate delivery.");

                if (receipt != null && (receipt.Received || historyIds.Contains(receipt.MessageId)))
                {
                    if (!receipt.Received)
                        WriteJson(receiptPath, receipt with { Received = true });
                    Complete(candidate, pending);
                    continue;
                }

                if (reconcileOnly)
                    continue;

                if (HasTerminalSibling(pending))
                {
                    if (candidate != pending)
                        File.Delete(candidate);
                    continue;
                }

                // Every receiver takes session then id and holds id through the append.
                // A claim with no receipt may belong to another host protocol. Use its lease.
                if (candidate != pending && receipt == null && !IsExpired(name))
                    continue;

                var envelope = ReadEnvelope(candidate);
                if (envelope == null || !envelope.IsValid(id, type))
                {
                    if (receipt != null)
                        throw new IOException("Inbox envelope changed while receipt was unresolved.");
                    File.Move(candidate, InboxFileName.DeadOf(pending));
                    continue;
                }
                if (envelope.To.Endpoint != sessionId)
                {
                    Fail(candidate, pending, "target_mismatch");
                    continue;
                }
                if (verdict == "refuse")
                {
                    Fail(candidate, pending, "refused");
                    continue;
                }
                if (verdict != "allow")
                    continue;

                // Bound a resume's added context. Remaining messages keep their queue state.
                if (received >= 4)
                    continue;
                var claim = candidate;
                if (candidate == pending)
                {
                    claim = InboxFileName.NewClaim(pending, _clock.GetUtcNow().ToUnixTimeMilliseconds(), Guid.NewGuid().ToString("N"));
                    File.Move(pending, claim);
                }

                var messageId = receipt?.MessageId ?? Guid.NewGuid().ToString("N")[..12];
                var intent = new Receipt(1, id, sessionId, messageId, Received: false);
                if (receipt == null)
                    WriteJson(receiptPath, intent);
                var mainFrom = envelope.From.Kind == "session"
                    ? await _sessions.GetMainSessionAsync(envelope.From.Id)
                    : null;
                var replyEndpoint = mainFrom != null ? envelope.From.Id : null;
                var message = Message.FromUser(Project(envelope, replyEndpoint)) with
                {
                    Id = messageId,
                    Source = MessageSource.SystemInjection
                };
                // On failure leave the intent and claim. A later resume verifies the
                // actual history before reusing the same Message.Id or completing done.
                var record = message.ToMessageRecord(sessionId);
                // Structured metadata for terminal rendering (InboxHandoffDetail): the
                // reminder payload above is LLM-facing; Details never enters LLM context.
                record.Details = new InboxHandoffDetail
                {
                    EnvelopeId = envelope.Id,
                    FromId = envelope.From.Id,
                    FromTitle = mainFrom?.Title,
                    Summary = envelope.Summary
                };
                await _sessions.AddMessageAtomicallyAsync(sessionId, record);
                WriteJson(receiptPath, intent with { Received = true });
                Complete(claim, pending);
                historyIds.Add(messageId);
                received++;
            }
        }
        SweepTerminalFiles(endpoint, sessionId, historyIds);
        return received;
    }

    // A consumed pair still has to keep HasPublished's idempotency signal (a
    // reused id must not be re-published, least of all to a second session),
    // but once the delivered message id is provably part of the session history
    // the pair can shrink: the .done envelope copy becomes a zero-byte tombstone
    // (its content has no reader - only the file name is checked) and the
    // .receipt goes away, because historyIds then carries the duplicate-delivery
    // protection on its own. Failed and dead files stay: they are the only
    // record that an envelope died, they are rare, and removing them would
    // weaken replay protection for their ids.
    private void SweepTerminalFiles(string endpoint, string sessionId, HashSet<string> historyIds)
    {
        foreach (var directory in TypeDirectories(endpoint))
        {
            foreach (var done in Files(directory)
                .Where(f => InboxFileName.IsDoneName(Path.GetFileName(f)))
                .Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(done);
                var id = InboxFileName.ExtractId(name);
                using var idLock = TryAcquire("id", id);
                if (idLock == null || !File.Exists(done))
                    continue;
                var receiptPath = InboxFileName.ReceiptOf(InboxFileName.Pending(directory, id));
                var (receipt, malformed) = ReadReceipt(receiptPath, id, sessionId);
                if (malformed || receipt is not { Received: true } || !historyIds.Contains(receipt.MessageId))
                    continue;
                // Tombstone first, receipt second: HasPublished treats any
                // surviving state file as evidence of publication, so a crash
                // between the two steps keeps the idempotency record. Best-effort:
                // a transient handle (Defender/indexer/backup) must not fail the
                // whole receive pass - the messages were already delivered.
                try
                {
                    File.WriteAllText(done, string.Empty);
                    if (File.Exists(receiptPath))
                        File.Delete(receiptPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Inbox sweep skipped {File} (locked or inaccessible).", done);
                }
            }
        }
    }

    // Deletes the session's inbox subtree. Terminal files' publication evidence
    // does not survive the session: re-publishing a consumed id to another live
    // session after this point is treated as a fresh delivery - the idempotency
    // window of a consumed id is bounded by the target session's lifetime.
    public async Task DeleteSessionAsync(string sessionId)
    {
        using var sessionLock = AcquireSession(sessionId);
        using var targetLock = Acquire("target", sessionId);
        await ReceiveAsync(sessionId, CancellationToken.None, reconcileOnly: true);
        // If the session could not be removed, leave its inbox alone.
        await _sessions.DeleteSessionAsync(sessionId);
        var endpoint = Path.Combine(_root, sessionId);
        var terminalIds = new List<string>();
        foreach (var directory in TypeDirectories(endpoint))
        {
            foreach (var queued in Files(directory).Where(IsQueued))
            {
                var id = InboxFileName.ExtractId(Path.GetFileName(queued));
                using var idLock = Acquire("id", id);
                if (File.Exists(queued))
                    Fail(queued, InboxFileName.Pending(directory, id), "target_deleted");
            }
            // Collect ids of terminal files so their lock slots can be reclaimed
            // once the subtree is gone. The slots are safe to delete: acquiring
            // recreates them via OpenOrCreate, and a delete against a handle we
            // hold (or any live handle) fails with a sharing violation and is
            // skipped. Same name guard as the sweep: stray short names must not
            // crash the deletion after the session itself is already gone.
            terminalIds.AddRange(Files(directory)
                .Select(f => Path.GetFileName(f))
                .Where(InboxFileName.IsTerminalName)
                .Select(InboxFileName.ExtractId));
        }

        // The session is gone: the queue entries were failed above and the
        // terminal files' duplicate-delivery evidence lived in the (now deleted)
        // history. Remove the subtree so dead sessions stop feeding the
        // HasPublished scan.
        if (Directory.Exists(endpoint))
        {
            try { Directory.Delete(endpoint, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Inbox subtree of deleted session {SessionId} could not be removed.", sessionId);
            }
        }

        var locksDirectory = InboxFileName.LocksDirectory(_root);
        foreach (var id in terminalIds.Distinct())
        {
            try { File.Delete(InboxFileName.LockSlot(locksDirectory, "id", id)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Lock slot of consumed message {MessageId} could not be reclaimed.", id);
            }
        }
    }

    private string GetInbound(string sessionId, string type)
    {
        var path = Path.Combine(_root, "config.json");
        try
        {
            var config = ReadJson<InboxConfig>(path, InboxEnvelope.MaxBytes);
            if (config?.Version is not (null or 1))
                return "ask";
            if (config?.Enabled?.TryGetValue(type, out var enabled) == true && !enabled)
                return "disabled";
            return config?.Inbound?.GetValueOrDefault(sessionId)?.GetValueOrDefault(type) ?? "allow";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return "ask";
        }
    }

    // Best-effort snapshot without delivery locks. An entry can change after inspection.
    public async Task<IReadOnlyList<InboxQueueEntry>> ListPendingAsync(string sessionId)
    {
        if (!InboxEnvelope.IsKernelId(sessionId) || await _sessions.GetMainSessionAsync(sessionId) == null)
            throw new ArgumentException("Inbox target is not an existing main session.");
        return TypeDirectories(Path.Combine(_root, sessionId)).SelectMany(Files).Where(IsQueued)
            .Select(path => (Directory: Path.GetDirectoryName(path)!, Id: InboxFileName.ExtractId(Path.GetFileName(path))))
            .Distinct()
            .Select(entry =>
            {
                var receiptPath = InboxFileName.ReceiptOf(InboxFileName.Pending(entry.Directory, entry.Id));
                try
                {
                    var (_, malformed) = ReadReceipt(receiptPath, entry.Id, sessionId);
                    return new InboxQueueEntry(entry.Id, Path.GetFileName(entry.Directory),
                        malformed ? InboxEntryState.HeldForRecovery : InboxEntryState.Queued,
                        malformed ? receiptPath : null);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new InboxQueueEntry(entry.Id, Path.GetFileName(entry.Directory),
                        InboxEntryState.ReceiptUnreadable, receiptPath);
                }
            })
            .OrderBy(entry => entry.Type, StringComparer.Ordinal)
            .ThenBy(entry => entry.Id, StringComparer.Ordinal)
            .ToArray();
    }

    // Phase 1 scans the whole inbox under the per-ID lock for global idempotency.
    // Phase 2 should bound this cost and clean up accumulated done/failed/dead files.
    private bool HasPublished(string id) =>
        Directories(_root).Where(path => InboxEnvelope.IsKernelId(Path.GetFileName(path)))
            .SelectMany(TypeDirectories).SelectMany(Files)
            .Any(path =>
            {
                var name = Path.GetFileName(path);
                return name.StartsWith(id, StringComparison.Ordinal) &&
                    (InboxFileName.IsQueuedName(name) || InboxFileName.IsTerminalName(name));
            });

    private bool IsExpired(string name) =>
        InboxFileName.TryParseClaimLeaseMs(name, out var stamp) &&
        stamp <= _clock.GetUtcNow().ToUnixTimeMilliseconds() - (long)Lease.TotalMilliseconds;

    private static bool IsQueued(string path) => InboxFileName.IsQueuedName(Path.GetFileName(path));

    private static IEnumerable<string> TypeDirectories(string endpoint) =>
        Directories(endpoint).Where(path => Types.Contains(Path.GetFileName(path), StringComparer.Ordinal));

    private static IEnumerable<string> Directories(string directory) =>
        Directory.Exists(directory)
            ? RegularEntries(directory, Directory.EnumerateDirectories)
            : [];

    private static IEnumerable<string> Files(string directory) =>
        RegularEntries(directory, Directory.EnumerateFiles);

    private static IEnumerable<string> RegularEntries(string directory, Func<string, IEnumerable<string>> enumerate)
    {
        EnsureRegular(directory);
        foreach (var entry in enumerate(directory))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0)
                yield return entry;
        }
    }

    private static void EnsureRegular(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Inbox paths cannot be reparse points.");
    }

    // Create + reparse-point verify, the recurring sequence for inbox-owned
    // directories. Returns the path so call sites stay expression-shaped.
    private static string EnsureRegularDirectory(string path)
    {
        Directory.CreateDirectory(path);
        EnsureRegular(path);
        return path;
    }

    private InboxFileLock? TryAcquire(string kind, string id)
    {
        EnsureRegularDirectory(_root);
        var locksDirectory = EnsureRegularDirectory(InboxFileName.LocksDirectory(_root));
        return InboxFileLock.TryAcquire(InboxFileName.LockSlot(locksDirectory, kind, id));
    }

    private InboxFileLock Acquire(string kind, string id) => TryAcquire(kind, id) ??
        throw new IOException($"Inbox {kind} '{id}' is busy. Try again after the current operation.");

    private async Task<InboxFileLock> AcquireShortAsync(string kind, string id, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handle = TryAcquire(kind, id);
            if (handle != null)
                return handle;
            await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), cancellationToken);
        }
        return Acquire(kind, id);
    }

    private static bool HasTerminalSibling(string pending) =>
        File.Exists(InboxFileName.DoneOf(pending)) ||
        File.Exists(InboxFileName.FailedOf(pending)) ||
        File.Exists(InboxFileName.DeadOf(pending));

    private static void Complete(string claim, string pending)
    {
        var done = InboxFileName.DoneOf(pending);
        if (File.Exists(done))
            File.Delete(claim);
        else
            File.Move(claim, done);
    }

    private void Fail(string claim, string pending, string code)
    {
        if (HasTerminalSibling(pending))
        {
            File.Delete(claim);
            return;
        }
        var failed = InboxFileName.FailedOf(pending);
        File.Move(claim, failed);
        try
        {
            var body = ReadJson<Dictionary<string, JsonElement>>(failed, InboxEnvelope.MaxBytes);
            if (body == null)
                return;
            body["_failure"] = JsonSerializer.SerializeToElement(new { code, at = _clock.GetUtcNow(), consumer = "cli" });
            WriteJson(failed, body);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private static InboxEnvelope? ReadEnvelope(string path)
    {
        try { return ReadJson<InboxEnvelope>(path, InboxEnvelope.MaxBytes); }
        catch (JsonException) { return null; }
        catch (InvalidDataException) { return null; }
    }

    private static (Receipt? Receipt, bool Malformed) ReadReceipt(string path, string id, string sessionId)
    {
        try
        {
            var receipt = ReadJson<Receipt>(path, 4096);
            var malformed = receipt != null && (receipt.Version != 1 || receipt.EnvelopeId != id ||
                receipt.Endpoint != sessionId || !InboxEnvelope.IsKernelId(receipt.MessageId));
            return (receipt, malformed);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return (null, true);
        }
    }

    private static T? ReadJson<T>(string path, int limit)
    {
        try
        {
            EnsureRegular(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > limit)
                throw new InvalidDataException("Inbox file exceeds its size limit.");
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            ReadOnlySpan<byte> json = bytes.AsSpan();
            if (json.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
                json = json[3..];
            return JsonSerializer.Deserialize<T>(json, Json) ?? throw new JsonException("Inbox file is empty.");
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }

    private static void WriteJson<T>(string path, T value) =>
        AtomicFile.Replace(path, stream =>
        {
            JsonSerializer.Serialize(stream, value, Json);
            ((FileStream)stream).Flush(flushToDisk: true);
        });

    private string Project(InboxEnvelope envelope, string? replyEndpoint)
    {
        string? invocationId = null;
        if (envelope.Type == "subagent")
        {
            if (envelope.Payload.TryGetProperty("invocationId", out var invocation) &&
                invocation.ValueKind == JsonValueKind.String && Guid.TryParseExact(invocation.GetString(), "N", out var call))
                invocationId = call.ToString("N");
            else
                _logger.LogWarning("Inbox subagent envelope {EnvelopeId} has a missing or invalid invocation ID.", envelope.Id);
        }

        // Keep sender-controlled strings inside JSON string literals. Default JSON escaping
        // encodes angle brackets and prevents the payload from closing the reminder wrapper.
        var data = JsonSerializer.Serialize(new
        {
            envelope.Id,
            envelope.Type,
            envelope.From,
            envelope.Summary,
            envelope.Body,
            envelope.Refs,
            envelope.ContextId,
            envelope.ReplyTo,
            replyEndpoint,
            invocationId
        }, ProjectionJson);
        // Wording lives in the core prompt template (Prompts/inbox-handoff.txt) so the
        // mechanism text is not an inline outlier (#53 discipline); delivery wording is
        // rendered there too - the old hardcoded "Passive" no longer mislabels active
        // envelopes. The template owns the <system-reminder> wrapper; payload stays inside
        // JSON string literals with default escaping (angle brackets encoded) so a sender
        // cannot close the wrapper early.
        return InboxInjectionPrompt.Render(envelope.Delivery, data);
    }

    private sealed record Receipt(int Version, string EnvelopeId, string Endpoint, string MessageId,
        [property: JsonRequired] bool Received);
    private sealed record InboxConfig(int Version, Dictionary<string, bool>? Enabled,
        Dictionary<string, Dictionary<string, string>>? Inbound);
}
