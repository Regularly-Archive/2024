namespace InsightaAI.Agent.Tools;

/// <summary>
/// Single source of truth for delegation-family tool names. Hosts must exclude the whole family
/// from subagent profiles and restricted registries to preserve the enforced delegation depth of 1;
/// scattering the raw strings across call sites is how depth-1 escapes happen unnoticed.
/// Since the 2026-11-19 merge the family is a single tool: delegate (delegations array, 1..10).
/// The former delegate_batch name only survives in historical session replay.
/// </summary>
public static class DelegationToolNames
{
    public const string Delegate = "delegate";

    /// <summary>All delegation-family tool names, for exclusion lists and consistency tests.</summary>
    public static readonly IReadOnlyList<string> All = [Delegate];
}
