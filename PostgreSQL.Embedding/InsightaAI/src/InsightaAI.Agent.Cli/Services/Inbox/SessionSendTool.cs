
using System.Text;
using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Services.Inbox;

internal sealed class SessionSendTool(
    HandoffInbox inbox, Func<string, string[], CancellationToken, Task<string>> ask) : ITool
{
    internal const string ToolName = "session_send";
    private const int BodyPreviewRunes = 200;
    public string Name => ToolName;

    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "Ask the user to send a passive handoff to an existing session ID. " +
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
                reply_to = new { type = "string", description = "Original Inbox message ID for a reply" }
            },
            required = new[] { "target", "summary" }
        })
    };

    public async Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context)
    {
        if (ReadString(args, "target", out var target) is { } targetError)
            return targetError;
        if (ReadString(args, "summary", out var summary) is { } summaryError)
            return summaryError;
        if (ReadString(args, "body", out var body) is { } bodyError)
            return bodyError;
        if (ReadString(args, "reference_path", out var reference) is { } referenceError)
            return referenceError;
        if (ReadString(args, "context_id", out var contextId) is { } contextError)
            return contextError;
        if (ReadString(args, "reply_to", out var replyTo) is { } replyError)
            return replyError;

        try
        {
            if (!InboxEnvelope.IsKernelId(context.SessionId) || !InboxEnvelope.IsKernelId(target) ||
                context.SessionId == target || string.IsNullOrWhiteSpace(summary) || summary.EnumerateRunes().Count() > 200 ||
                (body != null && Encoding.UTF8.GetByteCount(body) > InboxEnvelope.MaxBodyBytes) ||
                (reference != null && !Path.IsPathFullyQualified(reference)) ||
                (contextId != null && !InboxEnvelope.IsMessageId(contextId)) ||
                (replyTo != null && !InboxEnvelope.IsMessageId(replyTo)))
                return ToolResult.FromError("Invalid handoff target, content or reply IDs.");

            var preview = JsonSerializer.Serialize(new
            {
                target,
                summary,
                body = PreviewBody(body),
                reference,
                contextId,
                replyTo
            });
            var confirmed = await ask($"Send this passive handoff?\n{preview}", ["Cancel", "Send"],
                context.CancellationToken);
            if (confirmed != "Send")
                return ToolResult.FromError("Handoff was not approved.");

            var id = await inbox.SendAsync(context.SessionId!, target!, summary, body, contextId, replyTo,
                reference, cancellationToken: context.CancellationToken);
            return ToolResult.From(new { id, target, delivery = "passive" });
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return ToolResult.FromError(error.Message);
        }
    }

    private static ToolResult? ReadString(IDictionary<string, object> arguments, string name, out string? text)
    {
        text = null;
        if (!arguments.TryGetValue(name, out var value) || value == null)
            return null;
        switch (value)
        {
            case string str:
                text = str;
                return null;
            case JsonElement { ValueKind: JsonValueKind.String } json:
                text = json.GetString();
                return null;
            default:
                return ToolResult.FromError($"'{name}' must be a string.");
        }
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
