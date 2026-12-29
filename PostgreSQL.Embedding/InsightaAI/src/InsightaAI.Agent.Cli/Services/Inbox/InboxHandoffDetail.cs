using System.Text.Json;
using System.Text.Json.Serialization;

namespace InsightaAI.Agent.Cli.Services.Inbox;

/// <summary>
/// Structured metadata attached to inbox handoff injection messages via
/// <c>MessageRecord.Details</c>. The reminder text in the message body is written for the
/// LLM; this record is what the terminal renders instead of the raw payload. Persisted as
/// a top-level "details" JSON key and never projected into LLM context (same isolation
/// contract as delegate tool details, #34). Desktop is unaffected: injection messages do
/// not enter the live event stream, and desktop replay skips source=system_injection
/// records before any details access.
/// </summary>
public sealed record InboxHandoffDetail
{
    [JsonPropertyName("envelopeId")]
    public string EnvelopeId { get; init; } = "";

    [JsonPropertyName("fromId")]
    public string FromId { get; init; } = "";

    /// <summary>Sender display name resolved at delivery time; null falls back to FromId.</summary>
    [JsonPropertyName("fromTitle")]
    public string? FromTitle { get; init; }

    [JsonPropertyName("summary")]
    public string Summary { get; init; } = "";

    private static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Accepts both shapes the renderer can encounter: the strongly typed instance from
    /// in-memory injection, and a JsonElement after a message-history round trip.
    /// </summary>
    public static InboxHandoffDetail? TryFrom(object? details) => details switch
    {
        InboxHandoffDetail d => d,
        JsonElement { ValueKind: JsonValueKind.Object } e => Try(e.Deserialize<InboxHandoffDetail>(Read)),
        _ => null,
    };

    private static InboxHandoffDetail? Try(InboxHandoffDetail? d) =>
        d != null && !string.IsNullOrWhiteSpace(d.EnvelopeId) && !string.IsNullOrWhiteSpace(d.FromId) ? d : null;

    /// <summary>Friendly single-line label for terminal rendering; desktop-aligned wording.</summary>
    public string FormatLabel()
    {
        var title = string.IsNullOrWhiteSpace(FromTitle) ? FromId : FromTitle!;
        return $"收到来自 [{title}] 的消息：{Summary}";
    }
}
