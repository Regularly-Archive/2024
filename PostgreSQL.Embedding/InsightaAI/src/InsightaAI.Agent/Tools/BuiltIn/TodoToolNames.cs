namespace InsightaAI.Agent.Tools.BuiltIn;

/// <summary>
/// Single source of truth for todo-family tool names. Hosts must exclude the whole family
/// from subagent profiles and restricted registries (subagents have no session todo semantics);
/// scattering the raw strings across call sites is how exclusion drifts happen unnoticed.
/// </summary>
public static class TodoToolNames
{
    public const string Write = "todo_write";

    /// <summary>All todo-family tool names, for exclusion lists and consistency tests.</summary>
    public static readonly IReadOnlyList<string> All = [Write];
}
