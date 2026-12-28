
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Services.Inbox;

internal sealed class SessionSendTool(
    ILocalInbox inbox, Func<string, string[], CancellationToken, Task<string>> ask) : ITool
{
    internal const string ToolName = "session_send";
    private const int BodyPreviewRunes = 200;
    public string Name => ToolName;

    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "Send a handoff message to an existing session ID. " +
                      "Passive handoffs are read when the target session next runs; " +
                      "set wake=true to additionally ask the host to resume the target session when it is idle. " +
                      "Use the context and reply IDs from a received handoff for a reply.",
        Schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                target = new { type = "string", description = "Target session ID from the user's request or sessions list" },
                summary = new { type = "string", description = "Work to hand off in up to 200 characters" },
                body = new { type = "string", description = "Optional short task details" },
                reference_path = new { type = "string", description = "Optional absolute path to the handoff document" },
                context_id = new { type = "string", description = "Existing collaboration chain ID for a reply" },
                reply_to = new { type = "string", description = "Original Inbox message ID for a reply" },
                wake = new { type = "boolean", description = "Ask the host to resume the target session when idle" }
            },
            required = new[] { "target", "summary" }
        })
    };

    public async Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context)
    {
        string? target;
        string? summary;
        string? body;
        string? reference;
        string? contextId;
        string? replyTo;
        bool wake;
        try
        {
            target = ReadString(args, "target");
            summary = ReadString(args, "summary");
            body = ReadString(args, "body");
            reference = ReadString(args, "reference_path");
            contextId = ReadString(args, "context_id");
            replyTo = ReadString(args, "reply_to");
            wake = ReadBool(args, "wake");
            if (!InboxEnvelope.IsKernelId(context.SessionId) || !InboxEnvelope.IsKernelId(target) ||
                context.SessionId == target || string.IsNullOrWhiteSpace(summary) || summary.EnumerateRunes().Count() > 200 ||
                (body != null && Encoding.UTF8.GetByteCount(body) > InboxEnvelope.MaxBodyBytes) ||
                (reference != null && !Path.IsPathFullyQualified(reference)) ||
                (contextId != null && !InboxEnvelope.IsMessageId(contextId)) ||
                (replyTo != null && !InboxEnvelope.IsMessageId(replyTo)))
                return ToolResult.FromError("Invalid handoff target, content or reply IDs.");

            // Keep the passive preview byte-identical to Phase 1: only surface
            // "wake" when the caller actually requested a wake.
            object previewPayload = wake
                ? new
                {
                    target,
                    summary,
                    body = PreviewBody(body),
                    reference,
                    contextId,
                    replyTo,
                    wake
                }
                : new
                {
                    target,
                    summary,
                    body = PreviewBody(body),
                    reference,
                    contextId,
                    replyTo
                };
            // The default serializer escapes every non-ASCII char as \uXXXX,
            // which makes the confirmation preview unreadable for CJK text.
            var previewOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            var preview = JsonSerializer.Serialize(previewPayload, previewOptions);
            var confirmed = await ask(
                wake ? $"Send this handoff with a wake request?\n{preview}" : $"Send this passive handoff?\n{preview}",
                ["Cancel", "Send"], context.CancellationToken);
            if (confirmed != "Send")
                return ToolResult.FromError("Handoff was not approved.");

            var envelope = InboxEnvelope.Handoff(context.SessionId!, target!, summary,
                body, contextId, replyTo, reference, wake: wake);
            var id = await inbox.SendAsync(envelope, context.CancellationToken);
            return ToolResult.From(new { id, target, delivery = wake ? "wake" : "passive" });
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return ToolResult.FromError(error.Message);
        }
    }

    private static string? ReadString(IDictionary<string, object> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value) || value is null)
            return null;
        return value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
            _ => throw new ArgumentException($"'{name}' must be a string."),
        };
    }

    private static bool ReadBool(IDictionary<string, object> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value) || value is null)
            return false;
        return value switch
        {
            bool flag => flag,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            _ => throw new ArgumentException($"'{name}' must be a boolean."),
        };
    }

    private static string? PreviewBody(string? body)
    {
        if (body == null)
            return null;

        var length = 0;
        var count = 0;
        foreach (var rune in body.EnumerateRunes())
        {
            if (count++ == BodyPreviewRunes)
                return body[..length] + "…";
            length += rune.Utf16SequenceLength;
        }
        return body;
    }
}
