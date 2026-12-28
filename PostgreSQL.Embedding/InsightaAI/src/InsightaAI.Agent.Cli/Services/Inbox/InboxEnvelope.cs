
using System.Security.Cryptography;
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
    internal const int UlidLength = 26;
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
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
        => new(1, id ?? NewId(), "handoff", "handoff.v1", 1,
            new(targetId), new("session", senderId), createdAt ?? DateTimeOffset.UtcNow, summary, body,
            referencePath == null ? null : [new("handoff document", "file", referencePath)],
            contextId ?? NewId(), replyTo, active ? "active" : "passive", JsonSerializer.SerializeToElement(new { }));

    /// <summary>Subagent completion notification factory; id doubles as the chain context.</summary>
    public static InboxEnvelope SubagentNotification(string parentId, string childId, string id,
        string invocationId, string adapterKey, string status, DateTimeOffset? createdAt = null)
        => new(1, id, "subagent", "subagent.v1", 1, new(parentId),
            new("subagent", childId), createdAt ?? DateTimeOffset.UtcNow, $"Delegation {status}.", null,
            null, id, null, "passive", JsonSerializer.SerializeToElement(new { invocationId, adapterKey, status }));

    public static string NewId()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 5; i >= 0; i--)
        {
            bytes[i] = (byte)time;
            time >>= 8;
        }

        Span<char> result = stackalloc char[UlidLength];
        for (var i = 0; i < result.Length; i++)
        {
            // ULID starts with two zero bits, followed by the 128 timestamp/random bits.
            var value = 0;
            for (var j = 0; j < 5; j++)
            {
                var bit = i * 5 + j - 2;
                value = (value << 1) | (bit < 0 ? 0 : (bytes[bit / 8] >> (7 - bit % 8)) & 1);
            }
            result[i] = Alphabet[value];
        }
        return new string(result);
    }

    public bool IsValid(string fileId, string type) =>
        Version == 1 && Id == fileId && IsMessageId(Id) && IsMessageId(ContextId) &&
        (ReplyTo == null || IsMessageId(ReplyTo)) && Type == type &&
        PayloadVersion == 1 && PayloadType == $"{type}.v1" && Payload.ValueKind == JsonValueKind.Object &&
        IsKernelId(To?.Endpoint) && CreatedAt != default &&
        !string.IsNullOrWhiteSpace(Summary) && Summary.EnumerateRunes().Count() <= 200 &&
        (Body == null || Encoding.UTF8.GetByteCount(Body) <= MaxBodyBytes) &&
        (Refs == null || Refs.Length <= 16 && Refs.All(IsValidReference)) &&
        // "wake" is the pre-rename spelling of "active" (2026-12-28 term
        // migration); envelopes already on disk keep validating and hosts are
        // expected to treat it as "active" when deciding whether to resume.
        Delivery is null or "passive" or "active" or "wake" &&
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
