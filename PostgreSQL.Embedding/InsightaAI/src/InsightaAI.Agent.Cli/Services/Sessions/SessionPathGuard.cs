namespace InsightaAI.Agent.Cli.Services.Sessions;

/// <summary>
/// 会话与调用标识作为路径段的安全校验（单一实现）。
/// 这些 id 来自宿主（run 协议的 <c>--session</c>、desktop IPC、subagent 上下文），
/// 会直接拼进 <c>~/.insighta/sessions/{id}/...</c> 之类的路径；不做白名单就会
/// 被 <c>../..</c> 之类逃出会话根目录。
/// </summary>
public static class SessionPathGuard
{
    // Windows 在所有文件系统上保留这些设备名；创建 "~/.insighta/sessions/con" 会
    // 报一个难以理解的 IO 错误。宿主中立的值可能携带它们，故白名单显式拒绝。
    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// 是否可作为单个路径段：非空、仅 ASCII 字母数字与 '-'、且不是 Windows 保留设备名。
    /// 下划线被排除是有意的——它不常见于 GUID 派生的 id，却能说明值来自非受控输入。
    /// </summary>
    public static bool IsSafeSegment(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.All(static character => char.IsAsciiLetterOrDigit(character) || character == '-')
        && !ReservedWindowsDeviceNames.Contains(value);
}
