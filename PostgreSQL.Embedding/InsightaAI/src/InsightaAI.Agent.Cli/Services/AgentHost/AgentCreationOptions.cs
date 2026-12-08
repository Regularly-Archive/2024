using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.OAuth;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Cli.Services.AgentHost;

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
    /// <summary>
    /// Host-provided MCP OAuth credential store. CLI wires the SQLite implementation so tokens
    /// never sit in plaintext files; tests inject fakes (or a file store) without touching globals.
    /// </summary>
    public IMcpOAuthCredentialStore? McpOAuthStore { get; init; }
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
    /// Host-authoritative current project identity (P5 memory project internalization).
    /// Flows into AgentConfig and then ToolExecutionContext; memory tools use it to
    /// attribute project/reference memories. Null = no project context.
    /// </summary>
    public string? ProjectId { get; init; }
    /// <summary>Display name paired with <see cref="ProjectId"/>.</summary>
    public string? ProjectName { get; init; }
    /// <summary>
    /// Whether an interactive terminal is in the loop for this session (blocking prompts
    /// possible: chat's approval hook and ask_user). Drives tool-serialization in the
    /// factory (interactive + Default → serial, TODO #49) and the subagent parallel-forcing
    /// branch. Hosts must set this to false for statically preauthorized subagents and for
    /// run (IPC approval is id-keyed, no terminal). Renamed from
    /// EnableInteractiveToolPermission: after approval-hook attachment moved to the channel
    /// owners (chat/run applications), this flag no longer controls any hook — it only
    /// describes the session's terminal situation.
    /// </summary>
    /// <remarks>
    /// LONG-TERM: slated for removal (docs/TODO.md #50). Tool-execution scheduling is a
    /// channel decision just like approval-hook attachment; once hosts pass the final
    /// policy instead of a capability hint, this bool and the factory-side derivation
    /// disappear. Until then keep the fail-toward-serialization default (true): a chat
    /// site forgetting to opt out degrades to serial (safe), never parallel (TODO #49).
    /// </remarks>
    public bool IsInteractiveSession { get; init; } = true;
    /// <summary>
    /// Tool permission policy (permission-policy-design.md §4.2). Answers "whether to
    /// ask at all" — orthogonal to <see cref="IsInteractiveSession"/> which answers
    /// "whether a terminal is in the loop". FullAccess skips approval hooks entirely and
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
