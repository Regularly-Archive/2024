namespace InsightaAI.Agent.Storage;

/// <summary>
/// 工作目录路径归一化——会话 WorkDir 与项目 path 匹配的统一口径。
///
/// Windows 路径大小写不敏感、分隔符混用（/ 与 \）、尾分隔符与 \\?\ 扩展前缀
/// 都会让精确字符串比较静默 miss；所有跨记录的路径比较必须经过这里。
/// </summary>
public static class PathNormalizer
{
    private const string ExtendedPrefix = @"\\?\";

    /// <summary>Windows 文件系统大小写不敏感，其余平台保留大小写语义。</summary>
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// 归一化为规范形态：剥 \\?\ 扩展前缀、GetFullPath 展开、去尾部路径分隔符。
    /// 输入应为绝对路径；相对路径将基于当前进程工作目录展开（与 CWD 记录语义一致）。
    /// </summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        if (path.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
        {
            path = path[ExtendedPrefix.Length..];
        }

        return Path.GetFullPath(path).TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
    }

    /// <summary>归一化后比较两个路径；任一侧为空视为不匹配。</summary>
    public static bool Matches(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(Normalize(left), Normalize(right), PathComparison);
    }
}
