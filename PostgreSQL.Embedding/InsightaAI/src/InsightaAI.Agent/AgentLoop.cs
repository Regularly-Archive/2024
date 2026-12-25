using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Prompts;
using InsightaAI.Agent.Tools;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent;

/// <summary>
/// Agent 核心循环 — 负责 LLM 调用、工具执行、消息累积
/// 不关心 Hook 触发、System Prompt 构建、消息持久化等基础设施
/// </summary>
public sealed class AgentLoop
{
    /// <summary>单轮内截断续写的最大次数（防病态循环；正常 1-5 轮即完成）。</summary>
    private const int MaxContinuations = 16;

    /// <summary>连续无可见正文增量（no-progress）的最大次数，超过即止损放弃。</summary>
    private const int MaxNoProgressRounds = 2;

    /// <summary>
    /// 消息级截断拦截的错误文案。执行层错误消息常量（同族是 ToolRegistry 的
    /// "not found"/ToolArgumentReader 的 "Missing required parameter"），不是提示词模板。
    /// 拦截文案带预算注入（元培拍板）：request.MaxTokens 有值（AgentConfig.MaxTokens
    /// 显式配置）时告诉模型真实预算，让它自己换算分段大小——模型对自身 tokenizer 的
    /// 感知比静态字节数（如 ~12KB）准，且天然适配任意预算配置；无值时用中性措辞
    /// （pi final review P1：对配置值/模型上限/adapter 兜底三种成因都为真——Anthropic
    /// 通道无值时实际走 4096 兜底而非模型级上限，"model's maximum output limit" 会
    /// 强化模型对自身上限的错误信念、诱发重复截断）。分段指引与 FileWriteTool.
    /// Description、core-instructions 的前置引导保持机制性一致，尺寸决策不替模型做。
    /// </summary>
    private static string BuildTruncatedToolCallMessage(int? maxTokens)
    {
        // > 0 守卫：CLI 的 model add / 交互向导缺 <= 0 校验（既有不对称），防御漏入
        var cause = maxTokens is > 0 and int budget
            ? $"the response hit its configured output token limit ({budget} tokens), so its arguments may have been truncated."
            : "the response hit the output token limit, so its arguments may have been truncated.";
        var sizing = maxTokens is > 0
            ? "Plan each segment well under half of that budget."
            : "Keep each segment reasonably small.";
        return "Tool call was not executed: " + cause + " " +
               "Re-issue the tool call with complete arguments. " +
               "For large content, split it into segments: the first write_file creates the file, " +
               "subsequent write_file calls set append=true. " + sizing;
    }

    private readonly AgentConfig _config;
    private readonly ILlmClient _llmClient;
    private readonly ToolRegistry _toolRegistry;
    private readonly ToolCallExecutor _toolCallExecutor;
    private readonly Func<CancellationToken, Task<string>> _systemPromptBuilder;
    private readonly ILogger? _logger;
    private readonly Stop.StopDecisionPipeline? _stopPipeline;

    public AgentLoop(
        AgentConfig config,
        ILlmClient llmClient,
        ToolRegistry toolRegistry,
        ToolCallExecutor toolCallExecutor,
        Func<CancellationToken, Task<string>> buildSystemPrompt,
        ILogger? logger = null,
        Stop.StopDecisionPipeline? stopPipeline = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(llmClient);
        ArgumentNullException.ThrowIfNull(toolRegistry);
        ArgumentNullException.ThrowIfNull(toolCallExecutor);
        ArgumentNullException.ThrowIfNull(buildSystemPrompt);

        _config = config;
        _llmClient = llmClient;
        _toolRegistry = toolRegistry;
        _toolCallExecutor = toolCallExecutor;
        _systemPromptBuilder = buildSystemPrompt;
        _logger = logger;
        _stopPipeline = stopPipeline;
    }

    /// <summary>
    /// 运行 Agent Loop
    /// </summary>
    /// <param name="context">运行时上下文（已包含 system prompt + history + user input）</param>
    /// <param name="cancellationToken">取消令牌</param>
    public async IAsyncEnumerable<AgentEvent> RunAsync(
        ILoopContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var totalUsage = new TokenUsage();
        var stopwatch = Stopwatch.StartNew();
        // 上一份已上报的上下文占用估算（token）。RunAsync 每次调用即一个新 turn，
        // 局部变量天然实现「turnStart 重置为 0」的去抖语义。
        var lastReportedContextUsage = 0;

        // Stop 判定收束状态（stop-decision-design.md §4.7）：管线 per-turn 实例内部跟踪
        // 拒绝记录，撞 MaxToolRounds 时据此区分 MaxRounds 与 MaxRoundsUnfinished。
        var endReason = Stop.TurnEndReason.Natural;
        var unfinishedSummary = (string?)null;

        // 发送开始事件（Input 取刚追加的用户消息，供宿主渲染用户行）
        var lastMessage = context.Messages.Count > 0 ? context.Messages[^1] : null;
        yield return new AgentTurnStartEvent
        {
            AgentId = _config.Id,
            AgentName = _config.Name,
            Model = _config.Model,
            Input = lastMessage is { Role: MessageRole.User } ? lastMessage.GetTextContent() : string.Empty
        };

        // Agent Loop
        for (int round = 1; round <= _config.MaxToolRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 上下文压缩检查
            var compactionResult = await context.CompactIfNeededAsync(cancellationToken);
            if (compactionResult != null)
            {
                yield return new AgentContextCompactedEvent
                {
                    AgentId = _config.Id,
                    Strategy = compactionResult.StrategyName,
                    PreCompactTokens = compactionResult.PreCompactTokens,
                    PostCompactTokens = compactionResult.PostCompactTokens,
                    PreCompactMessages = compactionResult.PreCompactMessages,
                    PostCompactMessages = compactionResult.PostCompactMessages,
                    CompactedMessages = compactionResult.RequestMessages,
                    CompactThreshold = compactionResult.Threshold
                };
            }

            // 每轮重建 System Prompt（反映最新的 Skills 激活、Memory 等动态状态）
            if (context.Messages.Count > 0 && context.Messages[0].Role == MessageRole.System)
            {
                var rebuilt = await _systemPromptBuilder(cancellationToken);
                context.ReplaceMessage(0, Message.FromSystem(rebuilt));
            }
            var requestMessages = context.Messages.ToArray();

            // 上下文占用估算（压缩与 system prompt 重建后的最终输入状态，与请求口径一致）。
            // 差值 ≥ 50 token 才上报（对称去抖：压缩导致的骤降同样放行）；真实校准事件不去抖。
            var estimatedUsage = context.EstimateTokens();
            if (Math.Abs(estimatedUsage - lastReportedContextUsage) >= ContextUsageReportDeltaTokens)
            {
                lastReportedContextUsage = estimatedUsage;
                yield return new AgentContextUsageChangedEvent
                {
                    AgentId = _config.Id,
                    ContextTokens = estimatedUsage,
                    IsEstimated = true,
                    AvailableInputTokens = context.AvailableInputTokens,
                    MaxContextTokens = context.MaxContextTokens
                };
            }

            // 仅在最终 LLM 输入已确定后发送轮次开始事件。
            yield return new AgentRoundStartEvent
            {
                AgentId = _config.Id,
                Round = round
            };

            var request = new LlmRequest
            {
                Model = _config.Model,
                Messages = requestMessages,
                Tools = _toolRegistry.GetDefinitions(),
                Temperature = _config.Temperature,
                MaxTokens = _config.MaxTokens,
                ReasoningPreference = _config.ReasoningPreference
            };

            // 调用 LLM 并转发流事件
            var llmStream = _llmClient.Streaming(request);
            ErrorEvent? llmError = null;

            await foreach (var streamEvent in llmStream.WithCancellation(cancellationToken))
            {
                if (streamEvent is ErrorEvent errorEvent)
                {
                    llmError = errorEvent;
                    yield return CreateAgentErrorEvent(errorEvent);
                    continue;
                }

                yield return new AgentLlmStreamEvent
                {
                    AgentId = _config.Id,
                    StreamEvent = streamEvent
                };
            }

            // 获取最终响应
            var response = await llmStream.GetResponseAsync(cancellationToken);

            if (llmError != null || response.FinishReason == DoneReason.Error)
            {
                stopwatch.Stop();
                var error = llmError ?? CreateFallbackError();
                if (llmError == null)
                    yield return CreateAgentErrorEvent(error);

                yield return CreateFailedTurnEndEvent(context, totalUsage, stopwatch, round, error.Error.Message);
                yield break;
            }

            // 累计 token 用量
            totalUsage = AccumulateUsage(totalUsage, response.Usage);

            // LLM 响应完成后的真实占用校准
            var usageEvent = CreateRealContextUsageEvent(context, response.Usage);
            if (usageEvent != null)
            {
                yield return usageEvent;
            }

            // 构造助手消息（截断续写终结后再入历史，保证历史中是一条完整消息）
            var assistantMessage = new Message
            {
                Role = MessageRole.Assistant,
                Content = response.Content
            };

            // 检查是否有工具调用（去重：LLM 流可能重复发出同一工具名和原始参数的调用）
            var toolCalls = DeduplicateToolCalls(response.GetToolCalls());

            // 截断标记独立于收尾开关：只要可见正文被输出上限截断就如实标记，
            // 开关只控制是否续写。收尾管线终结后按最终响应更新。
            var wasTruncated = toolCalls.Length == 0 && IsTruncatedDelivery(response);
            if (toolCalls.Length == 0 && _config.EnableOutputContinuation
                && (!HasVisibleText(response.Content) || response.FinishReason == DoneReason.MaxTokens))
            {
                // 文本收尾管线：截断续写与空文本指令重试，全部在入历史前的请求级投影内消化，
                // 不消耗工具循环轮次，最终只合并为一条助手消息。
                var draft = new StringBuilder();
                AppendVisibleText(draft, response.Content);

                var outcome = new TextFinalizeOutcome { FinalResponse = response };
                await foreach (var evt in FinalizeTextResponseAsync(context, draft, outcome, cancellationToken))
                {
                    yield return evt;
                }

                if (outcome.Failed)
                {
                    // 收尾请求失败：与主循环错误路径一致（草稿不入历史，回合标记失败）
                    stopwatch.Stop();
                    yield return CreateFailedTurnEndEvent(context, totalUsage, stopwatch, round, outcome.ErrorMessage!);
                    yield break;
                }

                totalUsage = AccumulateUsage(totalUsage, outcome.Usage);
                response = outcome.FinalResponse!;

                // 收尾管线（截断续写/空文本重试）最终响应后的真实占用校准
                usageEvent = CreateRealContextUsageEvent(context, outcome.Usage);
                if (usageEvent != null)
                {
                    yield return usageEvent;
                }
                wasTruncated = IsTruncatedDelivery(response);
                if (wasTruncated)
                {
                    _logger?.LogWarning(
                        "Agent {AgentId} output still truncated after finalization rounds (max {Max} continuations).",
                        _config.Id, MaxContinuations);
                }

                // 有累积正文 → 合并为一条助手消息（正文 + 最后响应的非文本块）；全空 → 原样入历史
                if (draft.Length > 0)
                {
                    assistantMessage = MergeContinuationMessage(draft.ToString(), response.Content);
                }
            }

            await context.AddMessageAsync(assistantMessage);

            if (toolCalls.Length == 0)
            {
                yield return CreateRoundEndEvent(round, hasToolCalls: false);

                // 空文本守卫：模型可能以纯 thinking（或空内容）结束回复——典型原因是推理
                // 阶段耗尽输出预算被截断。仅记 Warning 日志，不向用户报错。
                if (!HasVisibleText(response.Content))
                {
                    if (_config.EnableOutputContinuation)
                    {
                        // 收尾管线已做过指令重试（含零增长止损）仍无正文：止损收束，
                        // 不再消耗主循环轮次空转——空消息已入历史，下一轮请求只会重演。
                        _logger?.LogWarning(
                            "Round {Round} of agent {AgentId} ended without visible text after finalization retries; finalizing with empty message.",
                            round, _config.Id);

                        stopwatch.Stop();
                        // 止损是产出失败路径而非模型停止决策，但若管线已发生轻推，
                        // 收束原因与未完成摘要必须保留给宿主（StoppedAfterNudge + summary），
                        // 否则 desktop 无法提示"任务未完成"（pi review Major#2 同源）。
                        endReason = _stopPipeline?.CurrentReasonHint ?? endReason;
                        unfinishedSummary ??= _stopPipeline?.UnfinishedSummary;
                        yield return CreateCompletedTurnEndEvent(
                            context, totalUsage, stopwatch, round, assistantMessage, wasTruncated,
                            endReason, unfinishedSummary);
                        yield break;
                    }

                    // 开关关闭：保持既有行为——还有剩余轮次就继续循环让模型补写正文；
                    // 已到最大轮次则落入 HandleMaxRoundsExceededAsync 强制收尾。
                    _logger?.LogWarning(
                        "Round {Round} of agent {AgentId} ended without visible text (thinking-only response, possible output truncation). {Action}",
                        round, _config.Id,
                        round < _config.MaxToolRounds
                            ? "Continuing with next round."
                            : "Falling back to max-rounds final answer.");

                    if (round < _config.MaxToolRounds)
                    {
                        continue;
                    }

                    break;
                }

                // Stop 判定（stop-decision-design.md §4.3）：模型想停 → 询问管线是否放行。
                // 最后一轮同样询问：无下一轮可 continue，但收束原因必须经过管线
                // （越界放行 + ReasonHint 感知轻推状态），否则 StoppedAfterNudge 会被
                // 静默抹平为 Natural（pi review Major#2）。空文本止损出口不询问，
                // 单独读管线状态（见上方止损分支）。管线为 null = 未装配，行为零变化。
                if (_stopPipeline is not null)
                {
                    var verdict = await _stopPipeline.EvaluateAsync(
                        round, _config.MaxToolRounds, assistantMessage, cancellationToken);
                    if (!verdict.AllowStop && verdict.InjectionMessage is not null)
                    {
                        // History 模式注入：入历史 + 落 MessageRecord（Source=SystemInjection），
                        // 消耗一个新 round，受 MaxToolRounds 总护栏约束。
                        await context.AddMessageAsync(verdict.InjectionMessage);
                        continue;
                    }

                    if (!verdict.AllowStop)
                    {
                        // 病态防御（pi review Nit#11）：策略拒绝但无注入消息（策略契约违规）——
                        // 当放行处理，Debug 留痕便于发现管线/策略实现漂移。
                        _logger?.LogDebug(
                            "Stop check of agent {AgentId} rejected without injection message; treating as allow-stop.",
                            _config.Id);
                    }

                    endReason = verdict.ReasonHint;
                    unfinishedSummary = verdict.UnfinishedSummary;
                }

                // 无工具调用，Agent 完成
                stopwatch.Stop();
                yield return CreateCompletedTurnEndEvent(
                    context, totalUsage, stopwatch, round, assistantMessage, wasTruncated,
                    endReason, unfinishedSummary);
                yield break;
            }

            // 消息级截断拦截（tool-args-and-file-serialization-design.md §3 Phase 2a）：
            // FinishReason=MaxTokens 时本轮 tool calls 的参数极可能被输出预算截断——残缺
            // JSON 已在 LLM 流聚合层被静默替换为 {}（LlmStream.FinalizePendingToolCalls），
            // 照常执行只会得到 Missing required parameter 并诱发重试循环。全部拒绝并回喂
            // 明确文案，让模型分段重发（pi agent-loop 同款策略；Registry 层空参检测是它的
            // 非截断场景保底）。伪结果必须逐调用入历史：Anthropic 要求 assistant tool_use
            // 与 tool_result 严格配对，只拒不补会 400 毒化会话；同时合成 Start/End 事件，
            // 保持 live 事件流与落盘历史对称（防 desktop 回放侧只见结果不见过程）。
            if (toolCalls.Length > 0 && response.FinishReason == DoneReason.MaxTokens)
            {
                var truncatedMessage = BuildTruncatedToolCallMessage(request.MaxTokens);
                _logger?.LogWarning(
                    "Round {Round} of agent {AgentId} finished with MaxTokens while holding {Count} tool call(s); rejecting all to avoid truncated arguments.",
                    round, _config.Id, toolCalls.Length);

                foreach (var toolCall in toolCalls)
                {
                    yield return new AgentToolStartEvent
                    {
                        AgentId = _config.Id,
                        ToolCallId = toolCall.Id,
                        ToolName = toolCall.Name,
                        Arguments = toolCall.Arguments.GetRawText()
                    };

                    yield return new AgentToolEndEvent
                    {
                        AgentId = _config.Id,
                        ToolCallId = toolCall.Id,
                        ToolName = toolCall.Name,
                        IsError = true,
                        ResultPreview = truncatedMessage
                    };

                    await context.AddMessageAsync(new Message
                    {
                        Role = MessageRole.ToolResult,
                        ToolCallId = toolCall.Id,
                        ToolName = toolCall.Name,
                        Content = [new TextBlock { Text = truncatedMessage }],
                        ToolResultState = new ToolResultState()
                    });
                }

                yield return CreateRoundEndEvent(round, hasToolCalls: true);
                continue;
            }

            // 执行工具
            if (_config.ParallelToolExecution && toolCalls.Length > 1)
            {
                await foreach (var evt in _toolCallExecutor.ExecuteToolsParallelAsync(toolCalls, cancellationToken))
                {
                    yield return evt;
                }
            }
            else
            {
                await foreach (var evt in _toolCallExecutor.ExecuteToolsSequentialAsync(toolCalls, cancellationToken))
                {
                    yield return evt;
                }
            }

            yield return CreateRoundEndEvent(round, hasToolCalls: true);

            // 将工具执行结果加入对话历史
            foreach (var result in _toolCallExecutor.Results)
            {
                await context.AddMessageAsync(new Message
                {
                    Role = MessageRole.ToolResult,
                    ToolCallId = result.ToolCall.Id,
                    ToolName = result.ToolCall.Name,
                    Content = result.Result.Content,
                    ToolResultState = result.State,
                    Details = result.Result.Details
                });
            }
        }

        // 超过最大轮次，让 LLM 生成最终回复
        await foreach (var evt in HandleMaxRoundsExceededAsync(
            context, totalUsage, stopwatch, _stopPipeline, cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// 处理超过最大轮次的情况
    /// </summary>
    private async IAsyncEnumerable<AgentEvent> HandleMaxRoundsExceededAsync(
        ILoopContext context,
        TokenUsage totalUsage,
        Stopwatch stopwatch,
        Stop.StopDecisionPipeline? stopPipeline,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {

        var snapshot = context.Messages.ToList();
        var prompt = await PromptTemplate.RenderAsync("reached-max-rounds");
        // 收尾 prompt 以裸 user 消息进请求快照（不入历史）。语义边界：收尾是"最终
        // 请求"（步数用完，停止干活、总结现状），与 SystemInjection 注入（系统提醒
        // 继续工作，stop-decision-design.md §4.6）方向相反，不得走投影注入管线，
        // 防止模型把收尾误读为又一次轻推（Step 1 曾顺手迁移进管线，已定稿退回）。
        snapshot.Add(Message.FromUser(prompt));

        // 最后一次调用 LLM 获取总结
        var finalRequest = new LlmRequest
        {
            Model = _config.Model,
            Messages = snapshot.ToArray(),
            Tools = [],
            Temperature = 0,
            MaxTokens = _config.MaxTokens,
            ToolChoice = ToolChoiceMode.None,
            ReasoningPreference = _config.ReasoningPreference
        };

        var finalStream = _llmClient.Streaming(finalRequest);
        ErrorEvent? finalError = null;
        await foreach (var streamEvent in finalStream.WithCancellation(cancellationToken))
        {
            if (streamEvent is ErrorEvent errorEvent)
            {
                finalError = errorEvent;
                yield return CreateAgentErrorEvent(errorEvent);
                continue;
            }

            yield return new AgentLlmStreamEvent
            {
                AgentId = _config.Id,
                StreamEvent = streamEvent
            };
        }

        var finalResponse = await finalStream.GetResponseAsync(cancellationToken);

        if (finalError != null || finalResponse.FinishReason == DoneReason.Error)
        {
            stopwatch.Stop();
            var error = finalError ?? CreateFallbackError();
            if (finalError == null)
                yield return CreateAgentErrorEvent(error);

            yield return CreateFailedTurnEndEvent(context, totalUsage, stopwatch,
                _config.MaxToolRounds, error.Error.Message);
            yield break;
        }

        // 累计 token 用量
        if (finalResponse.Usage != null)
        {
            totalUsage = new TokenUsage
            {
                InputTokens = totalUsage.InputTokens + finalResponse.Usage.InputTokens,
                OutputTokens = totalUsage.OutputTokens + finalResponse.Usage.OutputTokens,
                CacheHitTokens = totalUsage.CacheHitTokens + finalResponse.Usage.CacheHitTokens
            };

            // 超轮次强制收尾响应后的真实占用校准
            var finalUsageEvent = CreateRealContextUsageEvent(context, finalResponse.Usage);
            if (finalUsageEvent != null)
            {
                yield return finalUsageEvent;
            }
        }

        var finalMessage = new Message
        {
            Role = MessageRole.Assistant,
            Content = finalResponse.Content
        };

        // 添加最后一条助手消息
        await context.AddMessageAsync(finalMessage);
        stopwatch.Stop();

        yield return new AgentTurnEndEvent
        {
            AgentId = _config.Id,
            Result = new AgentResult
            {
                Status = AgentStatus.Completed,
                Message = finalMessage,
                Usage = totalUsage,
                Rounds = _config.MaxToolRounds,
                DurationMs = stopwatch.ElapsedMilliseconds,
                EstimatedContextTokens = context.EstimateTokens(),
                MaxContextTokens = context.MaxContextTokens,
                AvailableInputTokens = context.AvailableInputTokens,
                WasTruncated = finalResponse.FinishReason == DoneReason.MaxTokens,
                Reason = stopPipeline is { SawRejection: true }
                    ? Stop.TurnEndReason.MaxRoundsUnfinished
                    : Stop.TurnEndReason.MaxRounds,
                UnfinishedSummary = stopPipeline?.UnfinishedSummary
            }
        };
    }

    /// <summary>将 LLM 流错误映射为 Agent 级错误事件。</summary>
    private AgentErrorEvent CreateAgentErrorEvent(ErrorEvent errorEvent) => new()
    {
        AgentId = _config.Id,
        ErrorMessage = errorEvent.Error.Message,
        Recoverable = errorEvent.Recoverable
    };

    private static ErrorEvent CreateFallbackError() => new()
    {
        Error = new InvalidOperationException("LLM stream completed with an error."),
        Recoverable = false
    };

    private static AgentTurnEndEvent CreateFailedTurnEndEvent(
        ILoopContext context, TokenUsage usage, Stopwatch stopwatch, int round, string error) => new()
        {
            AgentId = context.AgentId,
            Result = new AgentResult
            {
                Status = AgentStatus.Failed,
                Error = error,
                Usage = usage,
                Rounds = round,
                DurationMs = stopwatch.ElapsedMilliseconds,
                EstimatedContextTokens = context.EstimateTokens(),
                MaxContextTokens = context.MaxContextTokens,
                AvailableInputTokens = context.AvailableInputTokens
            }
        };

    /// <summary>构造成功完成的回合结束事件（正常文本完成与止损收束共用）。收束原因默认 Natural。</summary>
    private static AgentTurnEndEvent CreateCompletedTurnEndEvent(
        ILoopContext context, TokenUsage usage, Stopwatch stopwatch, int round,
        Message assistantMessage, bool wasTruncated,
        Stop.TurnEndReason reason = Stop.TurnEndReason.Natural, string? unfinishedSummary = null) => new()
        {
            AgentId = context.AgentId,
            Result = new AgentResult
            {
                Status = AgentStatus.Completed,
                Message = assistantMessage,
                Usage = usage,
                Rounds = round,
                DurationMs = stopwatch.ElapsedMilliseconds,
                EstimatedContextTokens = context.EstimateTokens(),
                MaxContextTokens = context.MaxContextTokens,
                AvailableInputTokens = context.AvailableInputTokens,
                WasTruncated = wasTruncated,
                Reason = reason,
                UnfinishedSummary = unfinishedSummary
            }
        };

    private AgentRoundEndEvent CreateRoundEndEvent(int round, bool hasToolCalls) => new()
    {
        AgentId = _config.Id,
        Round = round,
        HasToolCalls = hasToolCalls
    };

    /// <summary>判断响应是否构成截断交付：可见正文被输出上限截断（空响应不算截断）。</summary>
    private static bool IsTruncatedDelivery(LlmResponse response) =>
        response.FinishReason == DoneReason.MaxTokens && HasVisibleText(response.Content);

    /// <summary>累加增量用量；增量为 null（流式未上报）时原样返回。</summary>
    private static TokenUsage AccumulateUsage(TokenUsage total, TokenUsage? increment)
    {
        if (increment == null)
        {
            return total;
        }

        return new TokenUsage
        {
            InputTokens = total.InputTokens + increment.InputTokens,
            OutputTokens = total.OutputTokens + increment.OutputTokens,
            CacheHitTokens = total.CacheHitTokens + increment.CacheHitTokens
        };
    }

    /// <summary>上下文占用估算事件的上报去抖阈值（token）。约一句话长度，环上不可见。</summary>
    private const int ContextUsageReportDeltaTokens = 50;

    /// <summary>
    /// 构造 LLM 响应完成后的真实占用校准事件。口径取 usage.input + output：
    /// 响应完成后消息列表已追加 output 部分，两者之和才是「响应后的当前占用」；
    /// 只取 input 会系统性偏低一个 output 的量。usage 为 null（流式未上报）时返回 null，跳过校准。
    /// </summary>
    private AgentContextUsageChangedEvent? CreateRealContextUsageEvent(ILoopContext context, TokenUsage? usage)
    {
        if (usage == null)
        {
            return null;
        }

        return new AgentContextUsageChangedEvent
        {
            AgentId = _config.Id,
            ContextTokens = usage.InputTokens + usage.OutputTokens,
            IsEstimated = false,
            AvailableInputTokens = context.AvailableInputTokens,
            MaxContextTokens = context.MaxContextTokens
        };
    }

    /// <summary>
    /// 按工具名及原始 JSON 参数文本移除重复的工具调用。
    /// </summary>
    internal static ToolCallBlock[] DeduplicateToolCalls(ToolCallBlock[] toolCalls)
    {
        if (toolCalls.Length <= 1) return toolCalls;

        var seen = new HashSet<string>();
        var result = new List<ToolCallBlock>(toolCalls.Length);

        foreach (var tc in toolCalls)
        {
            var key = $"{tc.Name}:{tc.Arguments.GetRawText()}";
            if (seen.Add(key))
            {
                result.Add(tc);
            }
        }

        return result.Count == toolCalls.Length ? toolCalls : result.ToArray();
    }

    /// <summary>判断响应是否包含非空白正文文本（thinking 与工具调用不算正文）。</summary>
    private static bool HasVisibleText(IEnumerable<ContentBlock> content) =>
        content.OfType<TextBlock>().Any(b => !string.IsNullOrWhiteSpace(b.Text));

    /// <summary>
    /// 文本收尾循环的结果载体（IAsyncEnumerable 方法无法直接返回值）。
    /// </summary>
    private sealed class TextFinalizeOutcome
    {
        /// <summary>进入收尾前的初始响应，随每次迭代更新为最近一次响应。</summary>
        public LlmResponse? FinalResponse { get; set; }

        /// <summary>收尾期间累计的 token 用量（不含初始响应）。</summary>
        public TokenUsage? Usage { get; set; }

        /// <summary>收尾请求是否失败。</summary>
        public bool Failed { get; set; }

        /// <summary>失败时的错误信息。</summary>
        public string? ErrorMessage { get; set; }
    }

    /// <summary>
    /// 文本收尾是否继续：无可见正文增量（no-progress）连续超限即止损；
    /// 草稿为空时继续注入指令要求模型直接输出；草稿被截断时继续续写。
    /// </summary>
    private static bool ShouldContinueFinalization(
        LlmResponse response, StringBuilder draft, int noProgressRounds, int continuations)
    {
        if (noProgressRounds >= MaxNoProgressRounds)
        {
            return false;
        }

        if (draft.Length == 0)
        {
            return true;
        }

        return response.FinishReason == DoneReason.MaxTokens && continuations < MaxContinuations;
    }

    /// <summary>
    /// 文本收尾循环：在请求级快照上累积草稿，处理截断续写与空文本响应，直到模型正常结束、
    /// 达到续写上限或连续 no-progress 止损。草稿为空时注入指令要求模型直接输出正文（不前置
    /// assistant 块）；草稿非空时以 assistant 草稿 + 续写指令延续。每次迭代的流事件实时转发给
    /// 消费者；结果（最终响应 / 用量 / 失败状态）写入 <paramref name="outcome"/>。
    /// </summary>
    private async IAsyncEnumerable<AgentEvent> FinalizeTextResponseAsync(
        ILoopContext context,
        StringBuilder draft,
        TextFinalizeOutcome outcome,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var usage = new TokenUsage();
        var continuations = 0;
        var noProgressRounds = 0;
        string? continuationPrompt = null;
        string? emptyTextPrompt = null;

        while (ShouldContinueFinalization(outcome.FinalResponse!, draft, noProgressRounds, continuations))
        {
            continuations++;

            var snapshot = context.Messages.ToList();
            var isEmptyTextRound = draft.Length == 0;
            if (isEmptyTextRound)
            {
                _logger?.LogInformation(
                    "Agent {AgentId} produced no visible text, requesting direct output ({NoProgress}/{Max}).",
                    _config.Id, noProgressRounds + 1, MaxNoProgressRounds);
                emptyTextPrompt ??= await PromptTemplate.RenderAsync("continue-after-empty");
            }
            else
            {
                _logger?.LogInformation(
                    "Agent {AgentId} output hit max tokens, continuing generation ({Count}/{Max}).",
                    _config.Id, continuations, MaxContinuations);
                snapshot.Add(new Message
                {
                    Role = MessageRole.Assistant,
                    Content = [new TextBlock { Text = draft.ToString() }]
                });
                continuationPrompt ??= await PromptTemplate.RenderAsync("continue-after-truncation");
            }

            snapshot.Add(Message.FromUser(isEmptyTextRound ? emptyTextPrompt! : continuationPrompt!));

            // 收尾是纯文本延续：不带工具，避免中途发起工具调用导致草稿悬空
            var finalizeRequest = new LlmRequest
            {
                Model = _config.Model,
                Messages = snapshot.ToArray(),
                Tools = [],
                Temperature = _config.Temperature,
                MaxTokens = _config.MaxTokens,
                ReasoningPreference = _config.ReasoningPreference
            };

            var finalizeStream = _llmClient.Streaming(finalizeRequest);
            ErrorEvent? finalizeError = null;

            await foreach (var streamEvent in finalizeStream.WithCancellation(cancellationToken))
            {
                if (streamEvent is ErrorEvent errorEvent)
                {
                    finalizeError = errorEvent;
                    yield return CreateAgentErrorEvent(errorEvent);
                    continue;
                }

                yield return new AgentLlmStreamEvent
                {
                    AgentId = _config.Id,
                    StreamEvent = streamEvent
                };
            }

            var finalizeResponse = await finalizeStream.GetResponseAsync(cancellationToken);

            if (finalizeError != null)
            {
                outcome.Failed = true;
                outcome.ErrorMessage = finalizeError.Error.Message;
                yield break;
            }

            if (finalizeResponse.Usage != null)
            {
                usage = AccumulateUsage(usage, finalizeResponse.Usage);
            }

            var lengthBefore = draft.Length;
            AppendVisibleText(draft, finalizeResponse.Content);
            noProgressRounds = draft.Length == lengthBefore ? noProgressRounds + 1 : 0;
            outcome.FinalResponse = finalizeResponse;
        }

        outcome.Usage = usage;
    }

    /// <summary>把响应中的可见正文文本追加到累积草稿。</summary>
    private static void AppendVisibleText(StringBuilder draft, ContentBlock[] content)
    {
        foreach (var text in content.OfType<TextBlock>())
        {
            draft.Append(text.Text);
        }
    }

    /// <summary>
    /// 合并截断续写结果为一条助手消息：累积正文文本 + 最后一次响应中的非文本块（thinking 等）。
    /// </summary>
    private static Message MergeContinuationMessage(string draftText, ContentBlock[] lastContent)
    {
        var blocks = new List<ContentBlock>(lastContent.Length + 1);
        blocks.AddRange(lastContent.Where(b => b is not TextBlock));
        blocks.Add(new TextBlock { Text = draftText });
        return new Message { Role = MessageRole.Assistant, Content = blocks.ToArray() };
    }
}
