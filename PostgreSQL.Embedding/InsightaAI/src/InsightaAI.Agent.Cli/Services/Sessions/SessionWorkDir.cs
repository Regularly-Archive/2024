using InsightaAI.Agent.Common;
using InsightaAI.Agent.Storage;

namespace InsightaAI.Agent.Cli.Services.Sessions;

/// <summary>
/// resume 时按会话记录的 WorkDir 校准进程工作目录：
/// AGENTS.md 加载与 bash / 文件工具的相对路径基准回到会话所属项目，
/// 与"切换 workspace 后 resume 旧会话"的场景解耦。
/// </summary>
public static class SessionWorkDir
{
    /// <summary>
    /// WorkDir 存在且目录有效时 SetCurrentDirectory 并返回 true；
    /// 否则保留当前 CWD 并返回 false（不阻塞会话，由调用方决定是否提示）。
    /// </summary>
    public static bool TryRestore(string? workDir)
    {
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
        {
            return false;
        }

        var normalized = PathNormalizer.Normalize(workDir);
        if (!PathNormalizer.Matches(Directory.GetCurrentDirectory(), normalized))
        {
            Directory.SetCurrentDirectory(normalized);
        }

        return true;
    }
}
