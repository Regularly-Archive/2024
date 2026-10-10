using InsightaAI.Agent.Models;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Run;

/// <summary>A non-interactive run accepted by <see cref="RunApplication"/>.</summary>
public sealed record RunRequest
{
    public required string Input { get; init; }
    public string? SessionId { get; init; }
    public string? ProfileId { get; init; }

    /// <summary>
    /// Working directory for a new session: validated and applied before session creation,
    /// so AGENTS.md loading and relative paths resolve against it. Ignored with --session,
    /// which always restores the session's own work directory.
    /// </summary>
    public string? WorkDir { get; init; }

    /// <summary>Temporary narrowing for a profile. It can only remove tools from the profile.</summary>
    public IReadOnlyList<string>? AllowedToolNames { get; init; }

    /// <summary>Where tool-approval decisions come from. Defaults to the legacy restrictive behavior.</summary>
    public RunPermissionMode Permission { get; init; } = RunPermissionMode.None;

    /// <summary>
    /// Thinking level for the main agent. Null keeps the model default behavior.
    /// Ignored with a subagent profile, which always runs on the model default.
    /// </summary>
    public ReasoningPreference? Thinking { get; init; }
}

/// <summary>How a run sources tool-permission decisions.</summary>
public enum RunPermissionMode
{
    /// <summary>No approval channel. Restrictive non-interactive tool registry applies.</summary>
    None,

    /// <summary>
    /// Permission requests are emitted as <c>permission.request</c> JSONL lines on stdout and answered
    /// on stdin with <c>{"type":"permission.response","id":...,"decision":"allow|allowAlways|deny"}</c>.
    /// Requires <c>Input</c> to come from an argument: stdin is reserved for responses.
    /// </summary>
    Ipc
}

/// <summary>The process-level outcome of a run. JSONL events carry the detailed diagnostics.</summary>
public sealed record RunExecutionResult
{
    public required int ExitCode { get; init; }
    public string? SessionId { get; init; }
    public AgentStatus? Status { get; init; }
}
