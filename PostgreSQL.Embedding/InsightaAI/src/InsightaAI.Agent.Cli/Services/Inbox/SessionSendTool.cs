
using System.Text;
using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Services.Inbox;

internal sealed class SessionSendTool(
    HandoffInbox inbox, Func<string, string[], CancellationToken, Task<string>> ask) : ITool
{
    internal const string ToolName = "session_send";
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
        try
        {
            var target = ReadString(args, "target");
            var summary = ReadString(args, "summary");
            var body = ReadString(args, "body");
            var reference = ReadString(args, "reference_path");
            var contextId = ReadString(args, "context_id");
            var replyTo = ReadString(args, "reply_to");
            if (!InboxEnvelope.IsKernelId(context.SessionId) || !InboxEnvelope.IsKernelId(target) ||
                context.SessionId == target || string.IsNullOrWhiteSpace(summary) || summary.EnumerateRunes().Count() > 200 ||
                (body != null && Encoding.UTF8.GetByteCount(body) > InboxEnvelope.MaxBodyBytes) ||
                (reference != null && !Path.IsPathFullyQualified(reference)) ||
                (contextId != null && !InboxEnvelope.IsMessageId(contextId)) ||
                (replyTo != null && !InboxEnvelope.IsMessageId(replyTo)))
                return ToolResult.FromError("Invalid handoff target, content or reply IDs.");

            var preview = JsonSerializer.Serialize(new { target, summary, body, reference, contextId, replyTo });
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

    private static string? ReadString(IDictionary<string, object> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value) || value == null)
            return null;
        return value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
            _ => throw new ArgumentException($"'{name}' must be a string.")
        };
    }
}
