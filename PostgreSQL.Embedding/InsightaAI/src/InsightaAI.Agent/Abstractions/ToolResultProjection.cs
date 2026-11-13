using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Abstractions;

public sealed record ToolResultRetentionPolicy
{
    public bool CanReplay { get; init; }
    public bool HasSideEffects { get; init; }
    public bool PreferPersistence { get; init; }
    public ToolResultRetentionLevel MinimumLevel { get; init; } = ToolResultRetentionLevel.Placeholder;
}

public sealed record ToolResultProjectionContext
{
    public required string ToolName { get; init; }
    public required string ToolCallId { get; init; }
    public required int OriginalLength { get; init; }
    public required Lazy<int> OriginalLineCount { get; init; }
    public ToolResultArtifactInfo? Artifact { get; init; }
}

public sealed record ToolResultProjection
{
    public required ContentBlock[] Content { get; init; }
    public required ToolResultRetentionLevel Level { get; init; }
}

/// <summary>工具只定义结果保留什么语义，不执行持久化或消息删除。</summary>
public interface IToolResultProjector
{
    ToolResultRetentionPolicy RetentionPolicy { get; }
    ToolResultProjection CreatePreview(ToolResult result, ToolResultProjectionContext context);
    ToolResultProjection CreatePlaceholder(ToolResultProjectionContext context);

    /// <summary>
    /// 事件预览带宽（#34 S1-1）：AgentToolEndEvent.ResultPreview 的截断宽度（字符数），
    /// null = 默认 100。桌面工具卡正文从事件预览取数，正文型工具（delegate 等）声明更大
    /// 带宽；执行器按本声明截断，终端侧再自行收紧显示。声明值应 ≥ LLM 投影长度，否则卡片
    /// 正文仍受投影限制。
    /// </summary>
    int? EventPreviewLength => null;
}
