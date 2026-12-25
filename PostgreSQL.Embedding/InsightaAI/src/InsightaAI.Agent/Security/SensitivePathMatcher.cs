using System.Text;
using System.Text.RegularExpressions;

namespace InsightaAI.Agent.Security;

/// <summary>
/// Matches file/directory paths against configured sensitive glob patterns (L1 of the security
/// design: block structured path-taking tools from touching declared sensitive locations before
/// execution). Both the pattern and the target are normalized before comparison: the home
/// shortcut expands to the user profile, relative segments collapse via <see cref="Path.GetFullPath"/>,
/// and comparison is case-insensitive (defensive default — an accidental case variant of a
/// sensitive location is worth blocking).
/// </summary>
/// <remarks>
/// Glob semantics: <c>**</c> spans directory segments (zero or more), <c>*</c> stays within one
/// segment, <c>?</c> matches one segment character. A pattern ending in <c>/**</c> also matches
/// the directory itself, so probing the folder directly is blocked just like its contents.
/// </remarks>
public static class SensitivePathMatcher
{
    private const string Separator = "[^/\\\\]"; // regex fragment: any char except separators

    /// <summary>Returns whether <paramref name="targetPath"/> is covered by <paramref name="pattern"/>.</summary>
    public static bool Matches(string pattern, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(targetPath))
            return false;

        var normalizedPattern = Normalize(pattern, isPattern: true);
        var normalizedTarget = Normalize(targetPath, isPattern: false);
        if (normalizedPattern.Length == 0 || normalizedTarget.Length == 0)
            return false;

        // A trailing '/**' rule also matches the directory itself (strip the '/**' suffix).
        var directoryOnly = EndsWithDoubleStarSegment(normalizedPattern)
            ? normalizedPattern[..^3]
            : null;

        return GlobMatches(normalizedPattern, normalizedTarget) ||
               (directoryOnly is not null && GlobMatches(directoryOnly, normalizedTarget));
    }

    private static bool EndsWithDoubleStarSegment(string normalized) =>
        normalized.EndsWith("/**", StringComparison.Ordinal) ||
        normalized.EndsWith("\\**", StringComparison.Ordinal);

    private static bool GlobMatches(string pattern, string target) =>
        Regex.IsMatch(target, GlobToRegex(pattern), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Expands the home shortcut. Targets additionally collapse to a rooted absolute form;
    /// patterns keep their glob characters (a full-path collapse would swallow '**' segments)
    /// and only get their separators unified.
    /// </summary>
    private static string Normalize(string value, bool isPattern)
    {
        var candidate = value.Trim();
        if (candidate.StartsWith('~'))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            candidate = candidate.Length == 1
                ? home
                : Path.Combine(home, candidate[2..].Replace('\\', '/').TrimStart('/'));
        }

        if (isPattern)
        {
            candidate = candidate.Replace('/', '\\');
            // Relative patterns (".env", "sub/creds.json") read as "anywhere below the root":
            // prefix '**' so they match instead of silently never hitting (review finding m4).
            if (!candidate.StartsWith("**") && !Path.IsPathRooted(candidate))
                candidate = "**\\" + candidate;
            return candidate;
        }

        try
        {
            candidate = Path.GetFullPath(candidate);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException
            or System.Security.SecurityException or IOException)
        {
            // Invalid path shapes cannot be normalized; keep the trimmed literal so obviously
            // hostile input still goes through the glob comparison instead of silently matching.
        }

        return candidate;
    }

    private static string GlobToRegex(string pattern)
    {
        var builder = new StringBuilder("\\A");
        for (var index = 0; index < pattern.Length; index++)
        {
            var current = pattern[index];
            if (current == '*' && index + 1 < pattern.Length && pattern[index + 1] == '*')
            {
                // Consume the whole '**' run as a cross-segment wildcard.
                while (index + 1 < pattern.Length && pattern[index + 1] == '*')
                    index++;

                if (index + 1 < pattern.Length && (pattern[index + 1] == '/' || pattern[index + 1] == '\\'))
                {
                    index++; // consume the separator after '**'
                    builder.Append("(?:").Append(Separator).Append("+[/\\\\])*");
                }
                else
                {
                    builder.Append(".*");
                }
            }
            else if (current == '*')
            {
                builder.Append(Separator).Append('*');
            }
            else if (current == '?')
            {
                builder.Append(Separator);
            }
            else
            {
                builder.Append(Regex.Escape(current.ToString()));
            }
        }

        builder.Append("\\z");
        return builder.ToString();
    }
}
