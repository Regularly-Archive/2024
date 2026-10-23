namespace InsightaAI.Agent.Skills;

/// <summary>
/// Skill 元数据（轻量级，用于启动时加载）
/// </summary>
public record SkillMetadata
{
    /// <summary>
    /// Skill 名称（小写字母、数字、连字符）
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Skill 描述（做什么、什么时候用）
    /// </summary>
    public required string Description { get; init; }

    /// <summary>
    /// 预批准的工具名列表（null = 未声明），如 ["Read", "Grep", "Bash(git:*)"]
    /// </summary>
    public string[]? AllowedTools { get; init; }

    /// <summary>
    /// 来源提供者名称
    /// </summary>
    public string? ProviderName { get; init; }

    /// <summary>
    /// 技能目录绝对路径（列表场景供展示/定位使用，加载场景可空）
    /// </summary>
    public string? DirectoryPath { get; init; }
}
