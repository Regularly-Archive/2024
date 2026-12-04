using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Storage.Todos;

namespace InsightaAI.Agent.Context.SystemPrompt;

/// <summary>
/// SystemPromptBuilder 的输入参数
/// </summary>
public sealed record SystemPromptParams
{
    /// <summary>用户自定义指令（来自 AgentConfig）</summary>
    public string CustomInstructions { get; init; } = "";

    /// <summary>项目级上下文（AGENTS.md），来自工作目录</summary>
    public string? AgentsMd { get; init; }

    /// <summary>全部可用 Skills 的元数据（包含已激活的 Skills）</summary>
    public IReadOnlyList<SkillMetadata>? AllSkills { get; init; }

    /// <summary>已激活的 Skills（含 Instructions）</summary>
    public IReadOnlyList<ISkill>? ActivatedSkills { get; init; }

    /// <summary>可用 MCP 服务器</summary>
    public IReadOnlyList<McpServerMetadata>? McpServers { get; init; }

    /// <summary>Memory 索引文本</summary>
    public string? MemoryIndex { get; init; }

    /// <summary>
    /// Todo 清单快照（write_todo 的模型只读视图，#35 路线 D+）。
    /// null/空 = 不注入（从未写过或显式清空，或 OnDemand 策略下本 Turn 已变更）；
    /// Turn 开始时读取一次，Turn 内复用（§3.4.3 冻结语义）。是否注入本体由
    /// <see cref="TodoInjection"/> 决定——OnDemand 且快照为空本体时仍可注入条数指引。
    /// </summary>
    public IReadOnlyList<TodoItem>? TodoSnapshot { get; init; }

    /// <summary>
    /// Todo 注入选项（策略/截断上限/是否列 completed）。null = 不注入任何 Todo 段落
    /// （工具被 Exclude 或宿主未装配 todo 语义）。
    /// </summary>
    public TodoContextInjectionOptions? TodoInjection { get; init; }
}
