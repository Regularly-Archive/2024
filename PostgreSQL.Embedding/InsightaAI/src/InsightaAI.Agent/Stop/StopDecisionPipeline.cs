using InsightaAI.Agent.Prompts;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Stop;

/// <summary>
/// Stop 判定装配选项（宿主装配面，stop-decision-design.md §4.2）：AgentFactory 在
/// EnableStopCheck 开启且有会话上下文时注册，Agent 创建 per-turn 管线时解析。
/// 容器未注册 = 行为零变化（AgentLoop 收到 null 管线，不询问直接收束）。
/// </summary>
public sealed record StopDecisionOptions
{
    /// <summary>行为档位（宿主装配，唯一行为事实源）。Step 1 仅装配 Soft。</summary>
    public required StopCheckMode Mode { get; init; }

    /// <summary>已实例化的策略集合（空集合 = 永远放行，等价零变化）。</summary>
    public required IReadOnlyList<IStopDecisionPolicy> Policies { get; init; }
}

/// <summary>
/// Stop 判定管线（per-turn 实例，Agent 每次 RunStreamAsync 创建 AgentLoop 时构造）。
/// 职责：遍历策略 → 合并反馈 → 产出注入消息；节奏控制（轻推/block 上限）收敛在此，
/// 策略只表达"判断"，不自带上限逻辑（§4.4）。策略异常 fail-open（护栏不能反向卡死循环）。
/// </summary>
public sealed class StopDecisionPipeline
{
    /// <summary>
    /// 单条 Feedback 的长度上限（超出截断）：压制 SessionMemoryCompact 摘要/会话记忆的污染面（§4.6）。
    /// 300 → 700（pi review M3）：stop-nudge 固定文案 ≈240 字符，300 上限下 todo 列表超过
    /// 1-2 项就会把行动指令尾巴截掉——恰在清单最满时丢失最重要的提示。700 约容纳 8 项
    /// 列表 + 完整指令；截断语义由 StopDecisionPipelineTests 以常量引用锁定，改值自动适应。
    /// </summary>
    public const int MaxFeedbackLength = 700;

    /// <summary>
    /// Hard 档连续 block 放行上限（§4.9，元培拍板：管线常量不做配置项——调成 1 会变相
    /// 降级为 Soft、调大则是无人值守烧钱开关）。3 的依据：claude-code #55754 无限 block
    /// 事故的反例下限——给模型两次修正机会，第三次仍要停即放行为 StopCheckGaveUp。
    /// </summary>
    public const int MaxStopHookBlocks = 3;

    /// <summary>注入消息包裹标签（Claude Code 同款，Anthropic 系对 XML 标签有训练偏置）。</summary>
    public const string ReminderOpenTag = "<system-reminder>";
    public const string ReminderCloseTag = "</system-reminder>";

    // 兜底文案走模板（stop-fallback.txt），加载层统一行尾规范（TODO #53 模板化迁移）。
    private static readonly string FallbackFeedback = PromptTemplate.Load("stop-fallback");

    private readonly StopDecisionOptions _options;
    private readonly string _sessionId;
    private readonly ILogger? _logger;
    private int _nudgeCount;
    private int _blockCount;
    private string? _lastUnfinishedSummary;

    public StopDecisionPipeline(StopDecisionOptions options, string sessionId, ILogger? logger = null)
    {
        _options = options;
        _sessionId = sessionId;
        _logger = logger;

        _logger?.LogInformation(
            "[{SessionId}] Stop decision pipeline assembled: mode={Mode}, policies=[{Policies}]",
            sessionId, options.Mode, string.Join(", ", options.Policies.Select(p => p.GetType().Name)));

        // Step 2：Hard 档已落地（本文件 MaxStopHookBlocks 分支），无装配护栏。
        // 行为事实源仍是 Mode（宿主装配面），管线不二次校验宿主的场景判断。
    }

    /// <summary>本 Turn 是否发生过策略拒绝（AgentLoop 决定 MaxRounds vs MaxRoundsUnfinished）。</summary>
    public bool SawRejection => _blockCount > 0;

    /// <summary>
    /// 当前轻推状态对应的收束原因提示（StoppedAfterNudge / Natural）。供不经过
    /// <see cref="EvaluateAsync"/> 的收束点读取（如空文本止损出口），避免这些路径
    /// 把已发生的轻推抹平为 Natural。
    /// </summary>
    public TurnEndReason CurrentReasonHint => ReasonHintForAllow();


    /// <summary>收束时未完成工作摘要（来自最近一次策略拒绝）。</summary>
    public string? UnfinishedSummary => _lastUnfinishedSummary;

    /// <summary>
    /// 模型想停（无 tool call 即将收束）时询问管线。越界轮次（无下一轮可 continue）
    /// 防御性放行，但收束原因仍感知轻推状态（StoppedAfterNudge 不因越界被抹平）。
    /// </summary>
    public async Task<StopVerdict> EvaluateAsync(
        int round, int maxToolRounds, Message? lastAssistantMessage, CancellationToken cancellationToken = default)
    {
        if (round >= maxToolRounds)
        {
            // 没有下一轮可 continue；放行让 AgentLoop 走完成路径。收束原因仍感知轻推
            // 状态：轻推后模型在最后一轮停 → StoppedAfterNudge（而非 Natural），否则
            // 收束原因会被越界防御静默抹平（pi review Major#2）。
            return Allow(ReasonHintForAllow());
        }

        var context = new StopEvaluationContext
        {
            SessionId = _sessionId,
            Mode = _options.Mode,
            Round = round,
            BlockCount = _blockCount + 1,
            MaxToolRounds = maxToolRounds,
            NudgeCount = _nudgeCount,
            LastAssistantMessage = lastAssistantMessage
        };

        var rejections = new List<StopDecision>();
        foreach (var policy in _options.Policies)
        {
            StopDecision decision;
            try
            {
                decision = await policy.EvaluateAsync(context, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // 取消传播对齐 loop 既有语义：OCE 是宿主中止信号，不按 fail-open 吞掉。
                throw;
            }
            catch (Exception ex)
            {
                // fail-open：策略异常视为放行 + Warning（与 SafeInvokeHookAsync 先例一致）。
                _logger?.LogWarning(ex,
                    "[{SessionId}] Stop policy {Policy} threw; treating as allow-stop.",
                    _sessionId, policy.GetType().Name);
                continue;
            }

            if (!decision.AllowStop)
            {
                rejections.Add(Normalize(decision));
            }
        }

        if (rejections.Count == 0)
        {
            return Allow(ReasonHintForAllow());
        }

        _blockCount++;
        _lastUnfinishedSummary = rejections
            .Select(r => r.UnfinishedSummary)
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

        if (_options.Mode == StopCheckMode.Hard && _blockCount >= MaxStopHookBlocks)
        {
            // Hard：连续拦截达上限 → 放行 + StopCheckGaveUp（受阻告警，宿主据此提示
            // 人工检查）。放行是投降不是尊重：模型三次都想撂挑子，任务大概率有真问题。
            _logger?.LogWarning(
                "[{SessionId}] Stop check: hard mode reached block limit ({Blocks}) -> giving up ({Reason}).",
                _sessionId, _blockCount, TurnEndReason.StopCheckGaveUp);
            return new StopVerdict
            {
                AllowStop = true,
                ReasonHint = TurnEndReason.StopCheckGaveUp,
                UnfinishedSummary = _lastUnfinishedSummary
            };
        }

        if (_options.Mode == StopCheckMode.Soft && _nudgeCount >= 1)
        {
            // Soft：已轻推过，模型再次停 → 尊重判断（大概率在等输入），收束为 StoppedAfterNudge。
            _logger?.LogInformation(
                "[{SessionId}] Stop check: model stopped again after nudge -> allowing stop ({Reason}).",
                _sessionId, TurnEndReason.StoppedAfterNudge);
            return new StopVerdict
            {
                AllowStop = true,
                ReasonHint = TurnEndReason.StoppedAfterNudge,
                UnfinishedSummary = _lastUnfinishedSummary
            };
        }

        // 首次拒绝：合并反馈为一条注入消息（绝不逐策略烧轮次）。
        _nudgeCount++;
        var merged = string.Join("\n", rejections.Select(r => r.Feedback));
        _logger?.LogInformation(
            "[{SessionId}] Stop check rejected at round {Round}: {Count} policy/policies -> nudging (nudge #{Nudge}). Unfinished: {Summary}",
            _sessionId, context.Round, rejections.Count, _nudgeCount, _lastUnfinishedSummary);
        return new StopVerdict
        {
            AllowStop = false,
            InjectionMessage = CreateHistoryInjection(merged),
            UnfinishedSummary = _lastUnfinishedSummary
        };
    }

    /// <summary>
    /// 请求级投影注入（<see cref="InjectionMode.RequestProjection"/> 语义，§4.6）：
    /// SystemInjection 标记 + system-reminder 包裹，但**由调用方决定不入历史**。
    /// 当前唯一消费者是 max-rounds 收尾 prompt（HandleMaxRoundsExceededAsync 迁移）；
    /// 收尾管线（FinalizeTextResponseAsync）的续写/重试指令在 Step 1 范围切割外，
    /// 未走本管线（pi 二轮 nit：注释不得超前实现）。入历史的注入请走
    /// <see cref="CreateHistoryInjection"/>。
    /// </summary>
    public Message CreateProjectionInjection(string text) =>
        BuildInjection(WrapReminder(text));

    /// <summary>
    /// 历史注入（<see cref="InjectionMode.History"/> 语义，§4.6）：入历史 + 落 MessageRecord
    /// （经 context.AddMessageAsync 常规链路），渲染层依据 Source 分流。
    /// </summary>
    public Message CreateHistoryInjection(string text) =>
        BuildInjection(WrapReminder(text));

    private static Message BuildInjection(string wrappedText) =>
        Message.FromUser(wrappedText) with { Source = MessageSource.SystemInjection };

    private static string WrapReminder(string feedback) =>
        $"{ReminderOpenTag}\n{feedback}\n{ReminderCloseTag}";

    private static StopDecision Normalize(StopDecision decision) =>
        string.IsNullOrWhiteSpace(decision.Feedback)
            ? decision with { Feedback = FallbackFeedback }
            : decision with { Feedback = Truncate(decision.Feedback) };

    private static string Truncate(string feedback) =>
        feedback.Length <= MaxFeedbackLength ? feedback : feedback[..MaxFeedbackLength] + "…";

    private TurnEndReason ReasonHintForAllow()
    {
        // Hard 档 block 达上限后的放行（含越界轮次/空文本止损等旁路收束点）：
        // StopCheckGaveUp 不得被抹平为 Natural（pi review Major#2 同源坑）。
        if (_options.Mode == StopCheckMode.Hard && _blockCount >= MaxStopHookBlocks)
        {
            return TurnEndReason.StopCheckGaveUp;
        }

        // Hard 非饱和放行（轻推后模型补完 todo 再停）：报 Natural——StoppedAfterNudge 的
        // 语义是"大概率在等输入"，无人值守下不可能成立（pi review M2）。
        if (_options.Mode == StopCheckMode.Hard)
        {
            return TurnEndReason.Natural;
        }

        return _nudgeCount > 0 ? TurnEndReason.StoppedAfterNudge : TurnEndReason.Natural;
    }

    private StopVerdict Allow(TurnEndReason hint) => new()
    {
        AllowStop = true,
        ReasonHint = hint,
        UnfinishedSummary = _lastUnfinishedSummary
    };
}

/// <summary>
/// 注入的两种持久化模式（§4.6）。管线不持有该枚举状态——模式由调用方选择
/// <see cref="StopDecisionPipeline.CreateProjectionInjection"/>（不入历史）或
/// <see cref="StopDecisionPipeline.CreateHistoryInjection"/>（入历史）表达。
/// </summary>
public enum InjectionMode
{
    /// <summary>仅请求投影，不入历史、不落 MessageRecord（max-rounds 收尾 prompt、收尾管线指令）。</summary>
    RequestProjection,

    /// <summary>入历史 + 落 MessageRecord（stop 轻推、未来 inbox 消息 / steer）。</summary>
    History
}
