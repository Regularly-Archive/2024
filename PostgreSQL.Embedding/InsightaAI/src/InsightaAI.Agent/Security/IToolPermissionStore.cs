namespace InsightaAI.Agent.Security;

/// <summary>
/// 会话级工具权限状态的持久化存储。
///
/// 进程内的权限决策（如 AllowAlways）随 Agent 实例生灭；该接口让宿主把决策
/// 外置到会话目录等载体，使授权状态在 chat resume 与 run 重启之间存活。
/// 接口按状态种类扩展方法，而不是暴露一个万能袋子。
/// </summary>
public interface IToolPermissionStore
{
    /// <summary>
    /// 加载会话的"始终允许"工具列表；无记录时返回空集合。
    /// </summary>
    Task<IReadOnlyList<string>> LoadAlwaysAllowedToolsAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 全量保存会话的"始终允许"工具列表（最后写入者获胜）。
    /// 实现应保证原子写入；持久化失败不应让调用方崩溃。
    /// </summary>
    Task PersistAlwaysAllowedToolsAsync(
        string sessionId,
        IReadOnlyList<string> toolNames,
        CancellationToken cancellationToken = default);
}
