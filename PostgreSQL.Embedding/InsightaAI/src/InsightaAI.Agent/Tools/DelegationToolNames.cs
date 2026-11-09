namespace InsightaAI.Agent.Tools;

/// <summary>
/// Single source of truth for delegation-family tool names. Hosts must exclude the whole family
/// from subagent profiles and restricted registries to preserve the enforced delegation depth of 1;
/// scattering the raw strings across call sites is how depth-1 escapes happen unnoticed.
/// </summary>
public static class DelegationToolNames
{
    public const string Delegate = "delegate";

    public const string Batch = "delegate_batch";

    /// <summary>All delegation-family tool names, for exclusion lists and consistency tests.</summary>
    public static readonly IReadOnlyList<string> All = [Delegate, Batch];
}
