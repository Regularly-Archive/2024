namespace InsightaAI.Agent.Stop;

using InsightaAI.LLM.Models;

/// <summary>
/// Stop 判定档位（stop-decision-design.md §4.5）。由宿主装配决定，不进用户配置面；
/// 判据是"屏幕前有没有人"：Soft = 人在环（轻推一次后放行），Hard = 无人值守（block 到上限）。
/// </summary>
public enum StopCheckMode
{
    /// <summary>人在环：轻推一次，模型再次停即放行（大概率在等输入）。</summary>
    Soft,

    /// <summary>无人值守：拦截到 block 上限才放行（Step 2 交付）。</summary>
    Hard
}

/// <summary>
/// 策略拒绝的严重度归因（遥测/措辞归因用）。不参与行为裁决——行为档位由
/// <see cref="StopCheckMode"/> 唯一决定（§4.4 一源单值），避免双源矛盾。
/// </summary>
public enum StopDecisionSeverity
{
    Soft,
    Hard
}

/// <summary>
/// Turn 收束原因（stop-decision-design.md §4.7）。落 <see cref="Models.AgentResult.Reason"/>，
/// 是宿主编排的抓手：desktop 依赖 MaxRoundsUnfinished 弹"继续跑？"。
/// </summary>
public enum TurnEndReason
{
    /// <summary>无策略拒绝，自然结束。</summary>
    Natural,

    /// <summary>轻推后模型仍选择停（大概率在等输入）。</summary>
    StoppedAfterNudge,

    /// <summary>撞 MaxToolRounds 强制收尾（既有行为）。</summary>
    MaxRounds,

    /// <summary>撞 MaxToolRounds 且存在策略拒绝记录（"还有 N 项待办，继续跑？"的依据）。</summary>
    MaxRoundsUnfinished,

    /// <summary>Hard 档连续 block 达上限后放弃（受阻告警信号，Step 2）。</summary>
    StopCheckGaveUp
}

/// <summary>
/// 策略评估上下文：由管线构建并填充，策略只读。
/// </summary>
public sealed record StopEvaluationContext
{
    /// <summary>会话 ID（策略定位状态源的钥匙，如 todos.json）。</summary>
    public required string SessionId { get; init; }

    /// <summary>当前档位（宿主装配）。</summary>
    public required StopCheckMode Mode { get; init; }

    /// <summary>当前轮次（1-based）。</summary>
    public required int Round { get; init; }

    /// <summary>
    /// 当前累计 block 次数（含本次，1-based；Hard 档措辞倒计时用，Soft 恒为 1）。
    /// </summary>
    public int BlockCount { get; init; } = 1;

    /// <summary>最大工具轮次（策略可感知总预算）。</summary>
    public required int MaxToolRounds { get; init; }

    /// <summary>本 Turn 已发生的轻推次数。</summary>
    public required int NudgeCount { get; init; }

    /// <summary>最后一条助手消息（可能为 null：thinking-only 等场景）。</summary>
    public Message? LastAssistantMessage { get; init; }
}

/// <summary>
/// 单个策略的裁决。AllowStop=false 表示有未完成工作、请求继续；
/// 拒绝时 Feedback 必填（管线对 null 兜底通用文案，防御空注入）。
/// </summary>
public sealed record StopDecision
{
    /// <summary>true = 放行结束；false = 请求继续。</summary>
    public required bool AllowStop { get; init; }

    /// <summary>拒绝时给模型的反馈文本（多个策略的反馈由管线合并为一条注入消息）。</summary>
    public string? Feedback { get; init; }

    /// <summary>严重度归因（遥测/措辞归因用，不参与行为裁决，见 <see cref="StopDecisionSeverity"/>）。</summary>
    public StopDecisionSeverity Severity { get; init; } = StopDecisionSeverity.Soft;

    /// <summary>收束时未完成工作的一句话摘要（如 "todo: 2 pending"），供宿主展示。</summary>
    public string? UnfinishedSummary { get; init; }

    /// <summary>放行的便捷构造。</summary>
    public static StopDecision Allow { get; } = new() { AllowStop = true };

    /// <summary>拒绝的便捷构造。</summary>
    public static StopDecision Reject(string feedback, string? unfinishedSummary = null,
        StopDecisionSeverity severity = StopDecisionSeverity.Soft) => new()
        {
            AllowStop = false,
            Feedback = feedback,
            UnfinishedSummary = unfinishedSummary,
            Severity = severity
        };
}

/// <summary>
/// 管线裁决结果：AgentLoop 依据它决定注入消息继续（continue）还是放行收束。
/// </summary>
public sealed record StopVerdict
{
    /// <summary>true = 放行结束；false = 注入 <see cref="InjectionMessage"/> 后继续。</summary>
    public required bool AllowStop { get; init; }

    /// <summary>拒绝时管线产出的注入消息（user role + system-reminder 包裹 + Source=SystemInjection）。</summary>
    public Message? InjectionMessage { get; init; }

    /// <summary>放行时的收束原因提示（Natural 或 StoppedAfterNudge）。</summary>
    public TurnEndReason ReasonHint { get; init; } = TurnEndReason.Natural;

    /// <summary>收束时未完成工作的一句话摘要（来自最近一次拒绝）。</summary>
    public string? UnfinishedSummary { get; init; }
}

/// <summary>
/// Stop 判定策略：模型想停（无 tool call 即将收束）时被询问是否放行。
/// 策略自己读自己的状态源（经构造注入的存储抽象），管线与 AgentLoop 不碰文件系统。
/// </summary>
public interface IStopDecisionPolicy
{
    /// <summary>评估是否允许结束当前 turn。</summary>
    Task<StopDecision> EvaluateAsync(StopEvaluationContext context, CancellationToken cancellationToken = default);
}
