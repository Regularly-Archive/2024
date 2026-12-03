using System.Text.Json;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Services.Subagents;

/// <summary>Host-neutral projection of the pi JSON-mode event subset the CLI adapter consumes.</summary>
public sealed record PiEvent
{
    public required string Type { get; init; }

    /// <summary>For <c>message_end</c>: the message role (<c>user</c> / <c>assistant</c>).</summary>
    public string? MessageRole { get; init; }

    /// <summary>For <c>message_end</c>: concatenated text blocks of the message.</summary>
    public string? Text { get; init; }

    /// <summary>
    /// For assistant <c>message_end</c> only: pi's normalized usage mapped onto the shared
    /// TokenUsage (InputTokens cache-inclusive, CacheHitTokens = cacheRead). Stream
    /// <c>message_update</c> events carry zero usage and are not projected. User
    /// <c>message_end</c> events never carry usage.
    /// </summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>For <c>tool_execution_*</c>: the pi tool name.</summary>
    public string? ToolName { get; init; }

    /// <summary>For <c>tool_execution_end</c>: whether pi reported the tool call as an error.</summary>
    public bool? ToolIsError { get; init; }

    /// <summary>For <c>agent_settled</c>: whether pi settled because the run was aborted.</summary>
    public bool? AgentSettledAborted { get; init; }
}

/// <summary>
/// Parses pi's JSON-mode event stream (one JSON object per LF-terminated line). pi's stream is
/// strictly LF-separated JSONL; callers feed lines from a stream reader and never need to worry
/// about Unicode line separators — a JSON string may legally contain U+2028/U+2029 and those
/// lines still parse because the separator handling stays with the stream reader.
/// </summary>
public static class PiJsonEventReader
{
    /// <summary>
    /// Parses one pi event line. Returns <c>null</c> for blank lines, malformed JSON and events
    /// outside the consumed subset — none of which abort the stream.
    /// </summary>
    public static PiEvent? TryParse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var typeProperty) ||
                typeProperty.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var type = typeProperty.GetString();
            if (string.IsNullOrEmpty(type))
                return null;

            var evt = new PiEvent { Type = type };

            if (type == "message_end" && root.TryGetProperty("message", out var message))
            {
                if (message.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.String)
                    evt = evt with { MessageRole = role.GetString() };

                if (evt.MessageRole == "assistant" && message.TryGetProperty("usage", out var usage) &&
                    usage.ValueKind == JsonValueKind.Object)
                {
                    // pi normalizes provider usage into input/output/cacheRead/cacheWrite; map it
                    // with the same cache-inclusive InputTokens convention as AnthropicAdapter.
                    var input = ReadUsageNumber(usage, "input");
                    var output = ReadUsageNumber(usage, "output");
                    var cacheRead = ReadUsageNumber(usage, "cacheRead");
                    var cacheWrite = ReadUsageNumber(usage, "cacheWrite");
                    evt = evt with
                    {
                        Usage = new TokenUsage
                        {
                            InputTokens = input + cacheRead + cacheWrite,
                            OutputTokens = output,
                            CacheHitTokens = cacheRead
                        }
                    };
                }

                if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    var text = string.Concat(content.EnumerateArray()
                        .Where(static block => block.ValueKind == JsonValueKind.Object &&
                                               block.TryGetProperty("type", out var blockType) &&
                                               blockType.ValueEquals("text"))
                        .Select(static block => block.TryGetProperty("text", out var textProperty)
                            ? textProperty.GetString()
                            : null));
                    evt = evt with { Text = text };
                }
            }

            if (type.StartsWith("tool_execution", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("toolName", out var toolName) && toolName.ValueKind == JsonValueKind.String)
                    evt = evt with { ToolName = toolName.GetString() };

                if (type == "tool_execution_end" && root.TryGetProperty("isError", out var isError) &&
                    isError.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    evt = evt with { ToolIsError = isError.GetBoolean() };
                }
            }

            if (type == "agent_settled" && root.TryGetProperty("aborted", out var aborted) &&
                aborted.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                evt = evt with { AgentSettledAborted = aborted.GetBoolean() };
            }

            return evt;
        }
        catch (JsonException)
        {
            // A malformed line must not kill the whole event stream; the final message_end is
            // what matters for the result.
            return null;
        }
    }

    private static int ReadUsageNumber(JsonElement usage, string propertyName) =>
        usage.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.Number &&
        property.TryGetInt32(out var value)
            ? value
            : 0;
}
