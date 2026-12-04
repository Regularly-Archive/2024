using InsightaAI.LLM.Models;
using System.Text.Json;

namespace InsightaAI.Agent.Storage.Sessions;

/// <summary>
/// Message (LLM) 与 MessageRecord (Storage) 之间的转换
/// </summary>
public static class MessageConverters
{
    private const string RoleUser = "user";
    private const string RoleAssistant = "assistant";

    /// <summary>
    /// 将 LLM Message 转换为存储用的 MessageRecord
    /// </summary>
    public static MessageRecord ToMessageRecord(this Message message, string? sessionId = null)
    {
        var contentItems = new List<ContentItem>();
        foreach (var block in message.Content)
        {
            ContentItem item = block switch
            {
                TextBlock text => new TextContent { Text = text.Text },
                ImageBlock image => new ImageContent
                {
                    MediaType = image.Source.MediaType,
                    Data = image.Source.Data
                },
                ToolCallBlock toolCall => new ToolCallContent
                {
                    Id = toolCall.Id,
                    Name = toolCall.Name,
                    Arguments = toolCall.Arguments.GetRawText()
                },
                ToolResultBlock toolResult => new ToolResultContent
                {
                    ToolCallId = toolResult.ToolCallId,
                    ToolName = toolResult.ToolName,
                    Text = toolResult.Content.OfType<TextBlock>().FirstOrDefault()?.Text,
                    IsError = toolResult.IsError
                },
                ThinkingBlock thinking => new ThinkingContent { Text = thinking.Thinking },
                _ => new TextContent { Text = "" }
            };
            contentItems.Add(item);
        }

        return new MessageRecord
        {
            SessionId = sessionId,
            Id = message.Id,
            Role = message.Role switch
            {
                MessageRole.User => RoleUser,
                MessageRole.Assistant => RoleAssistant,
                MessageRole.System => "system",
                MessageRole.ToolResult => "tool",
                _ => RoleUser
            },
            Content = contentItems,
            ToolCallId = message.ToolCallId,
            ToolName = message.ToolName,
            ToolResultState = message.ToolResultState,
            Details = message.Details,
            Source = message.Source switch
            {
                (MessageSource?)MessageSource.SystemInjection => "system_injection",
                _ => null
            },
            CreatedAt = message.Timestamp.UtcDateTime,
        };
    }

    /// <summary>
    /// 将存储用的 MessageRecord 转换为 LLM Message
    /// </summary>
    public static Message ToLlmMessage(this MessageRecord record)
    {
        var contentBlocks = record.Content.Select<ContentItem, ContentBlock>(item => item switch
        {
            TextContent text => new TextBlock { Text = text.Text },
            ImageContent image => new ImageBlock
            {
                Source = new ImageSource { MediaType = image.MediaType, Data = image.Data }
            },
            ToolCallContent toolCall => new ToolCallBlock
            {
                Id = toolCall.Id,
                Name = toolCall.Name,
                Arguments = JsonSerializer.Deserialize<JsonElement>(toolCall.Arguments)
            },
            ToolResultContent toolResult => new ToolResultBlock
            {
                ToolCallId = toolResult.ToolCallId,
                ToolName = toolResult.ToolName,
                Content = [new TextBlock { Text = toolResult.Text ?? "" }],
                IsError = toolResult.IsError
            },
            ThinkingContent thinking => new ThinkingBlock { Thinking = thinking.Text },
            _ => new TextBlock { Text = "" }
        }).ToList();

        // Source 读回：所有 role 分支共用（SystemInjection 恒为 user role，但防御性带全）。
        var source = record.Source == "system_injection" ? MessageSource.SystemInjection : (MessageSource?)null;

        return record.Role switch
        {
            RoleUser => new Message { Id = record.Id, Role = MessageRole.User, Content = contentBlocks.ToArray(), Timestamp = record.CreatedAt, Source = source },
            RoleAssistant => new Message { Id = record.Id, Role = MessageRole.Assistant, Content = contentBlocks.ToArray(), Timestamp = record.CreatedAt, Source = source },
            "system" => new Message { Id = record.Id, Role = MessageRole.System, Content = contentBlocks.ToArray(), Timestamp = record.CreatedAt, Source = source },
            "tool" => new Message
            {
                Id = record.Id,
                Role = MessageRole.ToolResult,
                ToolCallId = record.ToolCallId,
                ToolName = record.ToolName,
                Content = contentBlocks.ToArray(),
                ToolResultState = record.ToolResultState,
                Details = record.Details,
                Timestamp = record.CreatedAt,
                Source = source
            },
            _ => new Message { Id = record.Id, Role = MessageRole.User, Content = contentBlocks.ToArray(), Timestamp = record.CreatedAt, Source = source }
        };
    }
}
