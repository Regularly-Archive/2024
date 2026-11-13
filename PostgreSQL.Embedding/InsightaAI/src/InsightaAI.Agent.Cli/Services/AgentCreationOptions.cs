using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Cli.Services;

/// <summary>
/// 创建一个 Agent 所需的运行时上下文。
/// </summary>
public sealed record AgentCreationOptions
{
    public required CliConfig Config { get; init; }
    public required AuthConfig Auth { get; init; }
    public required ILlmClient LlmClient { get; init; }
    public required ModelEntry Model { get; init; }
    public required ToolRegistry ToolRegistry { get; init; }
    public required SkillRegistry SkillRegistry { get; init; }
    public required ISummaryService SummaryService { get; init; }
    public McpRegistry? McpRegistry { get; init; }
    public string? SessionId { get; init; }
    /// <summary>
    /// Host-provided thinking level for the main agent. Null keeps the model default behavior;
    /// subagent profiles always run with the model default and ignore this value.
    /// </summary>
    public ReasoningPreference? ThinkingPreference { get; init; }
    /// <summary>
    /// Host-provided vision model key override (run --vision-model). Null falls back
    /// to Config.VisionModel; both null leaves read_image unavailable, reporting the
    /// host-registered VisionUnavailableReason (e.g. non-multimodal primary) or a generic notice.
    /// </summary>
    public string? VisionModelOverride { get; init; }
    /// <summary>Host-validated user identity for this Agent instance.</summary>
    public string? UserId { get; init; }
    /// <summary>
    /// Whether this Agent may request interactive confirmation for selected tools.
    /// Hosts must set this to false for statically preauthorized subagents.
    /// </summary>
    public bool EnableInteractiveToolPermission { get; init; } = true;
    /// <summary>
    /// Tool permission policy (permission-policy-design.md §4.2). Answers "whether to
    /// ask at all" — orthogonal to <see cref="EnableInteractiveToolPermission"/> which
    /// answers "whether a channel exists". FullAccess skips approval hooks entirely and
    /// degrades ask_user to a no-op; SecurityPolicyHook (deny_list) still applies.
    /// </summary>
    public PermissionPolicy PermissionPolicy { get; init; } = PermissionPolicy.Default;
    /// <summary>
    /// Capability switches (skills/mcp/memory/planning/AGENTS.md), grant semantics with
    /// everything on by default — construct with reductions for subagent token trimming
    /// (cli-runtime-foundation-design.md §3.1). AgentFactory translates switched-off
    /// groups into AgentConfig.ExcludedToolNames and empty registries.
    /// </summary>
    public AgentCapabilityOptions CapabilityOptions { get; init; } = AgentCapabilityOptions.Full;
    /// <summary>
    /// Host-validated child Agent profile. CLI-owned identity, security and working-directory values remain authoritative.
    /// </summary>
    public AgentConfig? AgentConfigOverride { get; init; }
}
