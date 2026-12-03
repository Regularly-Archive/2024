using InsightaAI.Agent.Cli.Models;

namespace InsightaAI.Agent.Cli.Apps.Chat;

/// <summary>
/// Chat 用例入口。
/// 命令行适配层只负责绑定参数，具体聊天流程由该接口承载。
/// </summary>
public interface IChatApplication
{
    /// <param name="policyOverride">
    /// Explicit --permission-policy value; null falls back to config permission_policy.
    /// </param>
    Task<int> RunAsync(string? sessionId, bool continueLast = false, string? workDir = null, PermissionPolicy? policyOverride = null);
}
