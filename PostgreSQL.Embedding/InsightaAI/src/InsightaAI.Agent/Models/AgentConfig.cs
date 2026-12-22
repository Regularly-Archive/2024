using InsightaAI.LLM;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Security;
using InsightaAI.Agent.Stop;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Models;

/// <summary>
/// Agent 执行状态
/// </summary>
public enum AgentStatus
{
    /// <summary>空闲</summary>
    Idle,

    /// <summary>运行中</summary>
    Running,

    /// <summary>等待工具执行</summary>
    WaitingTool,

    /// <summary>已完成</summary>
    Completed,

    /// <summary>失败</summary>
    Failed,

    /// <summary>已中止</summary>
    Aborted
}

/// <summary>
/// Agent 配置
/// </summary>
public sealed record AgentConfig
{
    /// <summary>Agent 唯一标识</summary>
    public required string Id { get; init; }

    /// <summary>Agent 名称</summary>
    public required string Name { get; init; }

    /// <summary>用户自定义指令（作为动态 System Prompt 的 Layer 3）</summary>
    public string CustomInstructions { get; init; } = "";

    /// <summary>使用的模型</summary>
    public required string Model { get; init; }

    /// <summary>
    /// 模型提供方标识（可选）。与 Model 拼接为 "{provider}/{modelId}" 用户感知标签，
    /// 用于 token 用量按模型分组；null = 宿主未提供（旧调用方/无 provider 语境）。
    /// </summary>
    public string? Provider { get; init; }

    /// <summary>温度</summary>
    public double? Temperature { get; init; }

    /// <summary>最大 token 数</summary>
    public int? MaxTokens { get; init; }

    /// <summary>当前任务的产品层推理偏好，默认不干预模型行为。</summary>
    public ReasoningPreference ReasoningPreference { get; init; } = ReasoningPreference.Default;

    /// <summary>最大工具调用轮次 (防止无限循环)，默认 15</summary>
    public int MaxToolRounds { get; init; } = 15;

    /// <summary>是否并行执行同一轮中的多个工具调用，默认 true</summary>
    public bool ParallelToolExecution { get; init; } = true;

    /// <summary>
    /// Todo 清单注入 System Prompt 的选项（#35 Layer 4E）。null = 不注入（宿主未装配 todo 语义）。
    /// <see cref="Context.SystemPrompt.TodoInjectionStrategy.Always"/> 每 Turn 注入冻结快照；
    /// <see cref="Context.SystemPrompt.TodoInjectionStrategy.OnDemand"/> 只在该 Turn 尚未发生
    /// todo 变更时注入清单本体，否则退化为条数指引（依赖工具回显）。
    /// </summary>
    public Context.SystemPrompt.TodoContextInjectionOptions? TodoInjection { get; init; }

    /// <summary>
    /// 文本收尾管线开关：开启后主循环在入历史前处理截断续写与空文本响应
    /// （指令重试 + 零增长止损，均不消耗工具轮次）。默认关闭，保持既有行为
    /// （截断仅标记 WasTruncated、空文本消耗轮次继续循环）。
    /// </summary>
    public bool EnableOutputContinuation { get; init; } = false;

    /// <summary>
    /// Stop 判定开关（stop-decision-design.md）：开启后模型想停（无 tool call）时询问
    /// StopDecisionPipeline（TodoStopPolicy 等），有未完成工作则注入反馈继续。
    /// 用户配置面唯一开关（全局，无会话覆盖）；策略集合与 Soft/Hard 档位归宿主装配——
    /// 未装配管线时本开关无效果（行为零变化）。
    /// </summary>
    public bool EnableStopCheck { get; init; } = false;

    /// <summary>用户 ID（用于记忆系统）</summary>
    public string? UserId { get; init; }

    /// <summary>
    /// 当前项目 ID（宿主权威注入，P5 记忆项目内化）。工具执行时经 ToolExecutionContext
    /// 透出；save_memory 对 project/reference 类型记忆自动归属。null = 无项目上下文。
    /// </summary>
    public string? ProjectId { get; init; }

    /// <summary>当前项目显示名，与 <see cref="ProjectId"/> 同源。</summary>
    public string? ProjectName { get; init; }

    /// <summary>工作目录（用于加载 AGENTS.md 等项目上下文）</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>是否将工作目录中的 AGENTS.md 作为项目提示词上下文加载。</summary>
    public bool IncludeProjectInstructions { get; init; } = true;

    /// <summary>执行前强制拒绝的工具调用规则</summary>
    public IReadOnlyList<DenyRule> DenyRules { get; init; } = [];

    /// <summary>
    /// 敏感路径 glob 规则（L1）：命中即拒绝 read_file/write_file/edit_file/grep/glob 的路径参数。
    /// 硬边界——不弹审批、allowAlways 不可绕过；放行需修改配置。
    /// </summary>
    public IReadOnlyList<string> SensitivePaths { get; init; } = [];

    /// <summary>
    /// 当前 Agent 不可用的工具名称。这些工具不会暴露给 LLM，也不能被执行。
    /// </summary>
    public IReadOnlyList<string> ExcludedToolNames { get; init; } = [];

    /// <summary>自定义元数据</summary>
    public Dictionary<string, object>? Metadata { get; init; }
}

/// <summary>
/// Agent 执行结果
/// </summary>
public sealed record AgentResult
{
    /// <summary>执行状态</summary>
    public required AgentStatus Status { get; init; }

    /// <summary>最终助手消息；失败或取消时为空。</summary>
    public Message? Message { get; init; }

    /// <summary>Token 用量</summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>工具调用轮次</summary>
    public int Rounds { get; init; }

    /// <summary>执行时长 (ms)</summary>
    public long DurationMs { get; init; }

    /// <summary>错误信息 (如果失败)</summary>
    public string? Error { get; init; }

    /// <summary>预估的上下文 token 数</summary>
    public int EstimatedContextTokens { get; init; }

    /// <summary>最大上下文窗口大小</summary>
    public int MaxContextTokens { get; init; }

    /// <summary>扣除输出预留后的可用输入预算</summary>
    public int AvailableInputTokens { get; init; }

    /// <summary>最终输出是否因达到模型输出上限而不完整（续写次数耗尽或收尾轮截断）。</summary>
    public bool WasTruncated { get; init; }

    /// <summary>收束原因（stop-decision-design.md §4.7）：宿主编排的抓手，desktop 依据 MaxRoundsUnfinished 弹"继续跑？"。</summary>
    public TurnEndReason Reason { get; init; } = TurnEndReason.Natural;

    /// <summary>收束时未完成工作的一句话摘要（如 "todo: 2 pending"），来自最近一次策略拒绝；供宿主展示。</summary>
    public string? UnfinishedSummary { get; init; }
}

/// <summary>
/// Agent 上下文
/// </summary>
public sealed record AgentContext
{
    /// <summary>会话 ID</summary>
    public string? SessionId { get; init; }

    /// <summary>对话历史</summary>
    public List<Message> History { get; init; } = [];

    /// <summary>工作状态</summary>
    public Dictionary<string, object> State { get; init; } = [];

    /// <summary>取消令牌</summary>
    public CancellationToken CancellationToken { get; init; }
}
