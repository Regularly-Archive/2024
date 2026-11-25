using System.Text.Json.Serialization;

namespace InsightaAI.Agents.Subagents.Invocation;

/// <summary>
/// How a subagent's tool approvals and user questions reach the user
/// (cli-runtime-foundation-design.md §5, subagent-approval-policy-design.md).
/// Declared by the host on the parent agent; the shared package owns the vocabulary
/// so a future per-definition override can reference it without moving types.
/// 序列化形态由使用点决定：config.json 处经属性级 <see cref="CamelCaseEnumJsonAttribute"/>
/// 输出 "silent"/"passthrough"；事件流 / Metadata 等其它路径保持默认（整数或宿主自行配置），
/// 本枚举本身不挂全局 converter。
/// </summary>
public enum SubagentApprovalPolicy
{
    /// <summary>
    /// Subagents run silently under static preauthorization (the descriptor tool
    /// whitelist plus deny_list). Default — preserves the established behavior.
    /// </summary>
    Silent,

    /// <summary>
    /// Subagent approvals and asks pass through the parent agent's interaction
    /// channel; the user makes the final decision. Degrades to Silent with a
    /// warning when the host has no channel (e.g. full-access runs).
    /// </summary>
    Passthrough
}
