using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using System.Text;
using System.Text.Json;

namespace InsightaAI.LLM.Gemini;

/// <summary>
/// Google Gemini 适配器
/// 支持 Gemini Pro, Gemini Flash 等模型
/// </summary>
public class GeminiAdapter : IProviderAdapter
{
    public string Name => "gemini";
    public bool SupportsReasoning => true;
    public ReasoningMode SupportedReasoningModes => ReasoningMode.ThinkingBudget;

    public HttpRequestMessage CreateRequest(LlmRequest request, ProviderConfig config, bool stream)
    {
        request.ValidateForAdapter();
        var baseUrl = config.BaseUrl ?? "https://generativelanguage.googleapis.com/v1beta";
        var endpoint = stream
            ? $"{baseUrl.TrimEnd('/')}/models/{request.Model}:streamGenerateContent?alt=sse&key={config.ApiKey}"
            : $"{baseUrl.TrimEnd('/')}/models/{request.Model}:generateContent?key={config.ApiKey}";

        var body = BuildRequestBody(request);
        var json = JsonSerializer.Serialize(body, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        // 设置自定义头
        if (config.Headers != null)
        {
            foreach (var header in config.Headers)
            {
                httpRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        ReasoningOffPolicy.RecordTelemetry("gemini", request);
        return httpRequest;
    }

    public StreamEvent? ParseStreamEvent(string eventType, JsonElement data)
    {
        try
        {
            // Gemini SSE 格式: data.candidates[0].content.parts[0].text
            if (!data.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
            {
                return null;
            }

            var candidate = candidates[0];

            // 检查是否完成
            if (candidate.TryGetProperty("finishReason", out var finishReason))
            {
                var reason = finishReason.GetString();
                TokenUsage? usage = null;

                // 提取 usage
                if (data.TryGetProperty("usageMetadata", out var usageMetadata))
                {
                    usage = ParseUsage(usageMetadata);
                }

                return new DoneEvent
                {
                    Reason = reason switch
                    {
                        "STOP" => DoneReason.Complete,
                        "MAX_TOKENS" => DoneReason.MaxTokens,
                        "SAFETY" => DoneReason.Stop,
                        _ => DoneReason.Complete
                    },
                    Usage = usage
                };
            }

            // 解析内容
            if (candidate.TryGetProperty("content", out var content))
            {
                if (content.TryGetProperty("parts", out var parts) && parts.GetArrayLength() > 0)
                {
                    // Gemini 流式 chunk 的 functionCall 是完整对象（无 delta 增量），且一个 chunk
                    // 可能同时携带 thought / text / functionCall 多个 part。遍历取优先级最高的
                    // 事件：functionCall 优先（执行关键，避免被 thought/text part 挡住），其次
                    // 非 thought 文本；thought part（上游模型的思考，magpie 实测以 thought:true
                    // 返回）映射为 thinking 事件，不再混入正文。
                    StreamEvent? contentEvent = null;

                    foreach (var part in parts.EnumerateArray())
                    {
                        // functionCall 最优先：找到立即返回（已记录的 text/thought
                        // 事件随复合前置，不丢弃），确保不被同 chunk 的 part 挡住。
                        if (part.TryGetProperty("functionCall", out var functionCall))
                        {
                            return ParseFunctionCall(functionCall, contentEvent);
                        }

                        // 文本事件只记录第一个（text 或 thought），继续扫描后面的 part
                        // 寻找 functionCall；循环结束仍无 functionCall 才返回文本事件。
                        if (contentEvent is null &&
                            part.TryGetProperty("text", out var text) &&
                            text.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrEmpty(text.GetString()))
                        {
                            var value = text.GetString()!;
                            var isThought = part.TryGetProperty("thought", out var thoughtFlag) &&
                                            thoughtFlag.ValueKind == JsonValueKind.True;
                            contentEvent = isThought
                                ? new ThinkingDeltaEvent { Delta = value }
                                : new TextDeltaEvent { Delta = value };
                        }
                    }

                    return contentEvent;
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public LlmResponse ParseResponse(JsonElement response)
    {
        var content = new List<ContentBlock>();
        var model = string.Empty;
        var finishReason = DoneReason.Complete;
        TokenUsage? usage = null;

        // 提取 usage
        if (response.TryGetProperty("usageMetadata", out var usageMetadata))
        {
            usage = ParseUsage(usageMetadata);
        }

        if (response.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0)
        {
            var candidate = candidates[0];

            if (candidate.TryGetProperty("finishReason", out var fr))
            {
                finishReason = fr.GetString() switch
                {
                    "STOP" => DoneReason.Complete,
                    "MAX_TOKENS" => DoneReason.MaxTokens,
                    "SAFETY" => DoneReason.Stop,
                    _ => DoneReason.Complete
                };
            }

            if (candidate.TryGetProperty("content", out var contentObj))
            {
                if (contentObj.TryGetProperty("parts", out var parts))
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        // 函数调用
                        if (part.TryGetProperty("functionCall", out var functionCall))
                        {
                            content.Add(ParseFunctionCallBlock(functionCall));
                            continue;
                        }

                        // 文本内容。thought:true 是上游模型的思考（magpie 实测会作为普通
                        // text part 返回），不进正文，避免污染最终回复与后续消息历史。
                        if (part.TryGetProperty("text", out var text) &&
                            text.ValueKind == JsonValueKind.String)
                        {
                            var isThought = part.TryGetProperty("thought", out var thoughtFlag) &&
                                            thoughtFlag.ValueKind == JsonValueKind.True;
                            if (isThought)
                            {
                                continue;
                            }

                            var textValue = text.GetString();
                            if (!string.IsNullOrEmpty(textValue))
                            {
                                content.Add(new TextBlock { Text = textValue });
                            }
                        }
                    }
                }
            }
        }

        return new LlmResponse
        {
            Model = model,
            Content = content.ToArray(),
            FinishReason = finishReason,
            Usage = usage
        };
    }

    private static object BuildRequestBody(LlmRequest request)
    {
        var contents = new List<object>();

        // 提取系统指令
        object? systemInstruction = null;
        var systemMessage = request.Messages.FirstOrDefault(m => m.Role == MessageRole.System);
        if (systemMessage != null)
        {
            var systemText = systemMessage.GetTextContent();
            if (!string.IsNullOrEmpty(systemText))
            {
                systemInstruction = new
                {
                    parts = new[] { new { text = systemText } }
                };
            }
        }

        // 转换消息
        foreach (var message in request.Messages.Where(m => m.Role != MessageRole.System))
        {
            var role = message.Role switch
            {
                MessageRole.User => "user",
                MessageRole.Assistant => "model",
                MessageRole.ToolResult => "user",
                _ => "user"
            };

            var parts = new List<object>();

            foreach (var block in message.Content)
            {
                switch (block)
                {
                    case TextBlock text:
                        parts.Add(new { text = text.Text });
                        break;

                    case ImageBlock image:
                        parts.Add(new
                        {
                            inlineData = new
                            {
                                mimeType = image.Source.MediaType,
                                data = image.Source.Data
                            }
                        });
                        break;

                    case ToolCallBlock toolCall:
                        parts.Add(new
                        {
                            functionCall = new
                            {
                                name = toolCall.Name,
                                args = toolCall.Arguments
                            }
                        });
                        break;

                    case ToolResultBlock toolResult:
                        parts.Add(new
                        {
                            functionResponse = new
                            {
                                name = toolResult.ToolName,
                                response = new { content = toolResult.Content }
                            }
                        });
                        break;
                }
            }

            if (parts.Count > 0)
            {
                contents.Add(new { role, parts });
            }
        }

        // 构建工具定义
        object? tools = null;
        if (request.Tools != null && request.Tools.Length > 0)
        {
            tools = new[]
            {
                new
                {
                    functionDeclarations = request.Tools.Select(t => new
                    {
                        name = t.Name,
                        description = t.Description ?? "",
                        parameters = t.Schema
                    })
                }
            };
        }

        var body = new Dictionary<string, object>
        {
            ["contents"] = contents
        };

        if (systemInstruction != null)
        {
            body["systemInstruction"] = systemInstruction;
        }

        if (tools != null)
        {
            body["tools"] = tools;

            // 工具调用策略
            var mode = request.ToolChoice switch
            {
                ToolChoiceMode.None => "NONE",
                ToolChoiceMode.Auto => "AUTO"
            };
            body["tool_config"] = new
            {
                function_calling_config = new { mode }
            };
        }

        // 生成配置
        var generationConfig = new Dictionary<string, object>();
        if (request.MaxTokens.HasValue)
        {
            generationConfig["maxOutputTokens"] = request.MaxTokens.Value;
        }
        if (request.Temperature.HasValue)
        {
            generationConfig["temperature"] = request.Temperature.Value;
        }
        if (request.Reasoning is { } reasoning)
        {
            reasoning.Validate();
            switch (reasoning.Control)
            {
                case ReasoningControl.Off when ReasoningOffPolicy.Resolve("gemini", request) == ReasoningOffMode.ThinkingBudgetZero:
                    // Gemini: 0 is an explicit disable; omitting thinkingConfig keeps the model default.
                    generationConfig["thinkingConfig"] = new { thinkingBudget = 0 };
                    break;
                case ReasoningControl.Effort when reasoning.Effort == ReasoningEffortLevel.None:
                    throw new NotSupportedException(
                        "GeminiAdapter does not map ReasoningControl.Effort.None. Use an explicit Off mapping instead.");
                case ReasoningControl.Effort:
                    generationConfig["thinkingConfig"] = new
                    {
                        thinkingLevel = GetThinkingLevel(reasoning.Effort!.Value)
                    };
                    break;
                case ReasoningControl.Budget:
                    generationConfig["thinkingConfig"] = new
                    {
                        thinkingBudget = reasoning.BudgetTokens!.Value
                    };
                    break;
            }
        }
        if (generationConfig.Count > 0)
        {
            body["generationConfig"] = generationConfig;
        }

        return body;
    }

    private static string GetThinkingLevel(ReasoningEffortLevel effort) => effort switch
    {
        ReasoningEffortLevel.Minimal => "minimal",
        ReasoningEffortLevel.Low => "low",
        ReasoningEffortLevel.Medium => "medium",
        ReasoningEffortLevel.High => "high",
        _ => throw new NotSupportedException(
            $"GeminiAdapter does not support {effort} as a thinking level. " +
            "Use Minimal, Low, Medium, or High, or configure an explicit Off mapping.")
    };

    private static StreamEvent ParseFunctionCall(JsonElement functionCall, StreamEvent? contentEvent = null)
    {
        // Gemini 流式 chunk 的 functionCall 是完整对象（无 delta 增量），单 chunk 内
        // 以复合事件同时表达 Start+End，对齐 OpenAIResponseAdapter 的合法事件序：
        // - 曾只发 ToolCallStartEvent 并丢弃 args：聚合器 pending 参数停在空串，
        //   工具执行收到 "{}"（magpie 实测：bash Missing required parameter: command）。
        // - 曾只发 ToolCallEndEvent：desktop 直播渲染以 toolCallStart 建占位，
        //   无占位可对齐时 reducer 静默丢帧，工具调用在对话流中不可见。
        // ContentIndex 恒为 0（Gemini 无索引概念）；同一 chunk 携带多个 functionCall
        // 时仍只取第一个（并行调用撞索引为已知局限，见 ParseStreamEvent）。
        var block = ParseFunctionCallBlock(functionCall);
        var events = new List<StreamEvent>(3);
        // 同 chunk 已记录的 text/thought 事件前置进复合——直接 return 会把真实正文
        // 或思考内容静默丢弃（review Minor#2）。
        if (contentEvent is not null)
            events.Add(contentEvent);
        events.Add(new ToolCallStartEvent
        {
            ContentIndex = 0,
            ToolName = block.Name,
            ToolCallId = block.Id
        });
        events.Add(new ToolCallEndEvent { ToolCall = block });
        return new CompositeStreamEvent { Events = events };
    }

    private static ToolCallBlock ParseFunctionCallBlock(JsonElement functionCall)
    {
        var name = functionCall.GetProperty("name").GetString() ?? "";
        var args = functionCall.TryGetProperty("args", out var a) ? a : JsonSerializer.SerializeToElement(new { });

        return new ToolCallBlock
        {
            Id = ResolveToolCallId(functionCall),
            Name = name,
            Arguments = args
        };
    }

    /// <summary>
    /// 上游已提供 id（如 magpie 转译生成 OpenAI 风格 id）时优先使用，保持流式与
    /// 非流式路径一致；Gemini 原生 functionCall 无 id 字段，回落自生成。
    /// </summary>
    private static string ResolveToolCallId(JsonElement functionCall) =>
        functionCall.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()!
            : $"call_{Guid.NewGuid():N}";

    private static TokenUsage ParseUsage(JsonElement usage)
    {
        var promptTokens = usage.TryGetProperty("promptTokenCount", out var pt) ? pt.GetInt32() : 0;
        var completionTokens = usage.TryGetProperty("candidatesTokenCount", out var ct) ? ct.GetInt32() : 0;
        var cacheHit = 0;

        if (usage.TryGetProperty("cachedContentTokenCount", out var cached))
        {
            cacheHit = cached.GetInt32();
        }

        return new TokenUsage
        {
            InputTokens = promptTokens,
            OutputTokens = completionTokens,
            CacheHitTokens = cacheHit
        };
    }
}
