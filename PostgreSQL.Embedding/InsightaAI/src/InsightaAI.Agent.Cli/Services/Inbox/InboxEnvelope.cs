
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InsightaAI.Agent.Cli.Services.Inbox;

public sealed record InboxAddress(string Endpoint);
public sealed record InboxSender(string Kind, string Id);
public sealed record InboxReference(string Name, string Kind, string? Path = null, string? Description = null,
    string? SessionId = null, string? Reference = null);

public sealed record InboxEnvelope(
    int Version, string Id, string Type, string PayloadType, int PayloadVersion,
    InboxAddress To, InboxSender From, DateTimeOffset CreatedAt, string Summary,
    string? Body, InboxReference[]? Refs, string ContextId, string? ReplyTo,
    string? Delivery, JsonElement Payload)
{
    public const int MaxBytes = 64 * 1024;
    public const int MaxBodyBytes = 8 * 1024;
    internal const int UlidLength = UlidGenerator.Length;

    // Delivery vocabulary. "wake" is the pre-rename spelling of "active"
    // (2026-12-28 term migration); it survives as an accepted alias on the
    // wire and as a legacy parameter name in SessionSendTool.
    public const string DeliveryPassive = "passive";
    public const string DeliveryActive = "active";
    public const string DeliveryActiveAlias = "wake";
    private static readonly Regex MessageId = new("\\A[0-7][0-9A-HJKMNP-TV-Z]{25}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex KernelId = new("\\A[0-9a-f]{12}\\z", RegexOptions.CultureInvariant);

    public static bool IsMessageId(string? id) => id != null && MessageId.IsMatch(id);
    public static bool IsKernelId(string? id) => id != null && KernelId.IsMatch(id);

    /// <summary>
    /// Handoff envelope factory: pins the type and payload so callers only supply
    /// the collaboration fields. <paramref name="active"/> flips delivery from the
    /// passive default to "active", asking the host to resume the target session
    /// when it is idle (cross-session collaboration, Phase 2 simplified form).
    /// </summary>
    public static InboxEnvelope Handoff(string senderId, string targetId, string summary,
        string? body = null, string? contextId = null, string? replyTo = null,
        string? referencePath = null, string? id = null, DateTimeOffset? createdAt = null,
        bool active = false)
        => new(1, id ?? UlidGenerator.NewId(), "handoff", "handoff.v1", 1,
            new(targetId), new("session", senderId), createdAt ?? DateTimeOffset.UtcNow, summary, body,
            referencePath == null ? null : [new("handoff document", "file", referencePath)],
            contextId ?? UlidGenerator.NewId(), replyTo, active ? DeliveryActive : DeliveryPassive, JsonSerializer.SerializeToElement(new { }));

    /// <summary>Subagent completion notification factory; id doubles as the chain context.</summary>
    public static InboxEnvelope SubagentNotification(string parentId, string childId, string id,
        string invocationId, string adapterKey, string status, DateTimeOffset? createdAt = null)
        => new(1, id, "subagent", "subagent.v1", 1, new(parentId),
            new("subagent", childId), createdAt ?? DateTimeOffset.UtcNow, $"Delegation {status}.", null,
            null, id, null, DeliveryPassive, JsonSerializer.SerializeToElement(new { invocationId, adapterKey, status }));

    public bool IsValid(string fileId, string type) =>
        Version == 1 && Id == fileId && IsMessageId(Id) && IsMessageId(ContextId) &&
        (ReplyTo == null || IsMessageId(ReplyTo)) && Type == type &&
        PayloadVersion == 1 && PayloadType == $"{type}.v1" && Payload.ValueKind == JsonValueKind.Object &&
        IsKernelId(To?.Endpoint) && CreatedAt != default &&
        !string.IsNullOrWhiteSpace(Summary) && Summary.EnumerateRunes().Count() <= 200 &&
        (Body == null || Encoding.UTF8.GetByteCount(Body) <= MaxBodyBytes) &&
        (Refs == null || Refs.Length <= 16 && Refs.All(IsValidReference)) &&
        Delivery is null or DeliveryPassive or DeliveryActive or DeliveryActiveAlias &&
        (type switch
        {
            "handoff" => From is { Kind: "session" } && IsKernelId(From.Id) && From.Id != To?.Endpoint,
            "subagent" => From is { Kind: "subagent" } &&
                (IsKernelId(From.Id) || Guid.TryParseExact(From.Id, "N", out _) ||
                 Guid.TryParseExact(From.Id, "D", out _)),
            _ => false
        });

    private static bool IsValidReference(InboxReference? reference) =>
        reference is { Name.Length: > 0 } && (reference.Kind switch
        {
            "file" or "artifact" => reference.Path != null && Path.IsPathFullyQualified(reference.Path),
            "session" => IsKernelId(reference.SessionId) ||
                reference.Reference != null && Path.IsPathFullyQualified(reference.Reference),
            _ => false
        });
}
