namespace InsightaAI.Agent.Cli.Services.Inbox;

/// <summary>
/// Single source of truth for the on-disk inbox queue protocol names:
/// <c>{ulid}.json</c> (pending), <c>{ulid}.json.claim-cli-{unixMs}-{unique}</c>
/// (delivery lease), <c>{ulid}.json.done|.failed|.dead</c> (terminal),
/// <c>{ulid}.json.receipt</c> (delivery intent), <c>{path}.tmp-cli-{unixMs}-{unique}</c>
/// (publish staging) and <c>_locks/{kind}-{id}.lock</c> (lock slots).
/// Every construction and classification of these names must go through this
/// class so a suffix change cannot miss a call site; the idempotency and
/// recovery semantics of the queue live in these suffixes.
/// </summary>
internal static class InboxFileName
{
    public const int IdLength = InboxEnvelope.UlidLength;
    private const string QueueSuffix = ".json";
    private const string TmpMarker = ".tmp-cli-";
    // Two anchors for the same claim marker: constructions append to a pending
    // path (which already ends in ".json"), classifications see the whole rest
    // of the name after the id.
    private const string ClaimPathMarker = ".claim-cli-";
    private const string ClaimNameMarker = QueueSuffix + ClaimPathMarker;

    public const string DoneSuffix = ".done";
    public const string FailedSuffix = ".failed";
    public const string DeadSuffix = ".dead";
    public const string ReceiptSuffix = ".receipt";

    // Construction ------------------------------------------------------------

    /// <summary>The pending queue file: <c>{directory}/{id}.json</c>.</summary>
    public static string Pending(string directory, string id) => Path.Combine(directory, id + QueueSuffix);

    public static string ReceiptOf(string pendingPath) => pendingPath + ReceiptSuffix;
    public static string DoneOf(string pendingPath) => pendingPath + DoneSuffix;
    public static string FailedOf(string pendingPath) => pendingPath + FailedSuffix;
    public static string DeadOf(string pendingPath) => pendingPath + DeadSuffix;

    /// <summary>Staging name for atomic publication: <c>{path}.tmp-cli-{unixMs}-{unique}</c>.</summary>
    public static string NewTmp(string path, long unixMs, string unique) =>
        $"{path}{TmpMarker}{unixMs}-{unique}";

    /// <summary>Delivery lease name: <c>{pendingPath}.claim-cli-{unixMs}-{unique}</c>.</summary>
    public static string NewClaim(string pendingPath, long unixMs, string unique) =>
        $"{pendingPath}{ClaimPathMarker}{unixMs}-{unique}";

    /// <summary>The shared lock-slot directory under the inbox root.</summary>
    public static string LocksDirectory(string inboxRoot) => Path.Combine(inboxRoot, "_locks");

    /// <summary>Lock slot file: <c>{locksDirectory}/{kind}-{id}.lock</c>.</summary>
    public static string LockSlot(string locksDirectory, string kind, string id) =>
        Path.Combine(locksDirectory, $"{kind}-{id}.lock");

    // Classification (name-based; callers pass Path.GetFileName results) ------

    /// <summary>Any protocol file for a well-formed message id, in any state.</summary>
    public static bool IsMessageName(string name) =>
        name.Length > IdLength && InboxEnvelope.IsMessageId(name[..IdLength]);

    /// <summary>A waiting candidate: the pending file itself or a held claim.</summary>
    public static bool IsQueuedName(string name)
    {
        if (!IsMessageName(name))
            return false;
        var rest = name[IdLength..];
        if (rest == QueueSuffix)
            return true;
        return rest.StartsWith(ClaimNameMarker, StringComparison.Ordinal) &&
            TryParseLease(rest[ClaimNameMarker.Length..], out _);
    }

    /// <summary>The zero-byte tombstone swept after delivery is provably in history.</summary>
    public static bool IsDoneName(string name) =>
        IsMessageName(name) && name.EndsWith(DoneSuffix, StringComparison.Ordinal);

    /// <summary>Any end state: done, failed, dead, or a receipt (resolved or intent).</summary>
    public static bool IsTerminalName(string name) => IsMessageName(name) &&
        (name.EndsWith(DoneSuffix, StringComparison.Ordinal) ||
         name.EndsWith(FailedSuffix, StringComparison.Ordinal) ||
         name.EndsWith(DeadSuffix, StringComparison.Ordinal) ||
         name.EndsWith(ReceiptSuffix, StringComparison.Ordinal));

    public static string ExtractId(string name) => name[..IdLength];

    /// <summary>
    /// Parses the lease stamp out of a claim name
    /// (<c>{id}.json.claim-cli-{unixMs}-{unique}</c>). Returns false for names
    /// that are not claims or carry a malformed stamp.
    /// </summary>
    public static bool TryParseClaimLeaseMs(string name, out long unixMs)
    {
        unixMs = 0;
        if (!IsMessageName(name))
            return false;
        var rest = name[IdLength..];
        if (!rest.StartsWith(ClaimNameMarker, StringComparison.Ordinal))
            return false;
        return TryParseLease(rest[ClaimNameMarker.Length..], out unixMs);
    }

    /// <summary>"{unixMs}-{unique}": both segments required, stamp non-negative.</summary>
    private static bool TryParseLease(string lease, out long unixMs)
    {
        unixMs = 0;
        var separator = lease.IndexOf('-');
        return separator > 0 && long.TryParse(lease[..separator], out unixMs) && unixMs >= 0;
    }
}
