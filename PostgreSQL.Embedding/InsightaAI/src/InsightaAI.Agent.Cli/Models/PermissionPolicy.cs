using System.Text.Json.Serialization;

namespace InsightaAI.Agent.Cli.Models;

/// <summary>
/// Tool-execution permission policy, orthogonal to the interaction channel
/// (docs/architecture/permission-policy-design.md): the channel decides how a
/// question is asked (terminal / IPC JSONL), the policy decides whether it is
/// asked at all. Session/task-scoped and explicitly chosen via --permission-policy —
/// deliberately not a config.json key. JSON values are snake_case
/// (default / full_access) for desktop IPC and future persisted slots.
/// </summary>
public enum PermissionPolicy
{
    /// <summary>
    /// Per-call approval via the channel's hook (terminal prompt / IPC JSONL).
    /// The user may answer AllowAlways to skip later approvals of the same tool.
    /// </summary>
    [JsonStringEnumMemberName("default")]
    Default,

    /// <summary>
    /// Unattended: no approval hook is attached and tools execute directly;
    /// ask_user degrades to a no-op answer so the agent keeps no blocking
    /// wait-points. <c>SecurityPolicyHook</c> (deny_list) still applies — it is a
    /// safety floor, not an approval mechanism. Equivalent to Codex YOLO mode or
    /// Claude Code bypassPermissions.
    /// </summary>
    [JsonStringEnumMemberName("full_access")]
    FullAccess
}

/// <summary>Shared parsing for <c>--permission-policy</c> values across commands.</summary>
public static class PermissionPolicyParser
{
    /// <summary>
    /// Parses a policy value. Null/empty maps to a null policy (unspecified — the
    /// config-level default then applies). Returns false for an unknown non-empty value.
    /// </summary>
    public static bool TryParse(string? value, out PermissionPolicy? policy)
    {
        switch (value?.ToLowerInvariant())
        {
            case null or "":
                policy = null;
                return true;
            case "default":
                policy = PermissionPolicy.Default;
                return true;
            case "full-access" or "fullaccess" or "full_access":
                policy = PermissionPolicy.FullAccess;
                return true;
            default:
                policy = null;
                return false;
        }
    }
}
