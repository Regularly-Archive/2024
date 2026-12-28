
using System.Text;
using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Services.Inbox;

// Sending approval is owned by the permission system (TerminalPermissionHook /
// IpcPermissionHook): the tool executes directly once that gate allows it,
// instead of running a private in-tool confirmation.
internal sealed class SessionSendTool(ILocalInbox inbox) : ITool
{
    internal const string ToolName = "session_send";
    public string Name => ToolName;

    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "Send a handoff message to an existing session ID. " +
                      "Passive handoffs are read when the target session next runs; " +
                      "set active=true to additionally ask the host to resume the target session when it is idle. " +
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
                active = new { type = "boolean", description = "Ask the host to resume the target session when idle" }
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
        bool active;
        try
        {
            target = ReadString(args, "target");
            summary = ReadString(args, "summary");
            body = ReadString(args, "body");
            reference = ReadString(args, "reference_path");
            contextId = ReadString(args, "context_id");
            replyTo = ReadString(args, "reply_to");
            // "wake" is the pre-rename alias of "active" (2026-12-28 term migration),
            // accepted so older callers keep working.
            active = ReadBool(args, "active") || ReadBool(args, "wake");
            if (!InboxEnvelope.IsKernelId(context.SessionId) || !InboxEnvelope.IsKernelId(target) ||
                context.SessionId == target || string.IsNullOrWhiteSpace(summary) || summary.EnumerateRunes().Count() > 200 ||
                (body != null && Encoding.UTF8.GetByteCount(body) > InboxEnvelope.MaxBodyBytes) ||
                (reference != null && !Path.IsPathFullyQualified(reference)) ||
                (contextId != null && !InboxEnvelope.IsMessageId(contextId)) ||
                (replyTo != null && !InboxEnvelope.IsMessageId(replyTo)))
                return ToolResult.FromError("Invalid handoff target, content or reply IDs.");

            var envelope = InboxEnvelope.Handoff(context.SessionId!, target!, summary,
                body, contextId, replyTo, reference, active: active);
            var id = await inbox.SendAsync(envelope, context.CancellationToken);
            return ToolResult.From(new { id, target, delivery = active ? "active" : "passive" });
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
}
