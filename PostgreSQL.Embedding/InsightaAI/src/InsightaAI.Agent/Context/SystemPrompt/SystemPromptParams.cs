using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Storage;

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
    /// Todo 清单快照（todo_write 的模型只读视图，#35 路线 D+）。
    /// null/空 = 不注入（从未写过或显式清空）；Turn 开始时读取一次，Turn 内复用（§3.4.3 冻结语义）。
    /// </summary>
    public IReadOnlyList<TodoItem>? TodoSnapshot { get; init; }
}
