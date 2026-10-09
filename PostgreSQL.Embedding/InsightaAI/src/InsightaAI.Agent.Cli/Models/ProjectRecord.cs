namespace InsightaAI.Agent.Cli.Models;

/// <summary>
/// 项目注册表条目。身份为 12-hex 随机 id（生成后不变，会话经 ProjectId 引用）；
/// path 为归一化绝对路径，是可变定位属性，兼任 upsert 查找键。
/// </summary>
public sealed record ProjectRecord
{
    public required string Id { get; init; }
    public required string Path { get; init; }
    public string? Name { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

/// <summary>projects.json 文档结构。</summary>
public sealed record ProjectsFile
{
    public int Version { get; init; } = 1;
    public List<ProjectRecord> Projects { get; init; } = [];
}
