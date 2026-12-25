using System.Text.Json;
using System.Text.RegularExpressions;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Hooks;

namespace InsightaAI.Agent.Security;

/// <summary>
/// Enforces two pre-declared boundaries before a tool can execute: command deny rules for bash
/// and sensitive-path rules for structured path-taking tools (L1 of the security design).
/// Both are hard deny boundaries — unlike the interactive permission gate they never prompt,
/// and allow-always grants cannot bypass them.
/// </summary>
public sealed class SecurityPolicyHook : IToolHook
{
    /// <summary>
    /// Path-bearing arguments per tool name; their values are checked against sensitive paths.
    /// read_image deliberately stays out (decision 2026-12-18): its source argument is primarily
    /// a screen/file reference and adding it is tracked separately.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> PathArgumentNames =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["read_file"] = ["file_path"],
            ["write_file"] = ["file_path"],
            ["edit_file"] = ["file_path"],
            ["grep"] = ["path"],
            ["glob"] = ["path"],
        };

    private readonly IReadOnlyList<DenyRule> _denyRules;
    private readonly IReadOnlyList<string> _sensitivePaths;

    public IReadOnlyList<string> TargetTools { get; }

    public bool EvaluateWhenToolAlwaysAllowed => true;

    public SecurityPolicyHook(
        IReadOnlyList<DenyRule>? denyRules = null,
        IReadOnlyList<string>? sensitivePaths = null)
    {
        _denyRules = denyRules ?? [];
        _sensitivePaths = sensitivePaths ?? [];
        TargetTools = PathArgumentNames.Keys.Concat(["bash"]).ToArray();
    }

    public Task<ToolHookResult> OnBeforeExecutionAsync(
        string toolName,
        string arguments,
        ToolExecutionContext context)
    {
        if (_denyRules.Count > 0 && toolName == "bash" && IsDenyListMatch(arguments))
            return Task.FromResult(ToolHookResult.DenyByPolicy);

        if (_sensitivePaths.Count > 0 &&
            PathArgumentNames.TryGetValue(toolName, out var argumentNames) &&
            MatchesSensitivePath(arguments, argumentNames))
        {
            return Task.FromResult(ToolHookResult.DenyByPolicy);
        }

        return Task.FromResult(ToolHookResult.Allow);
    }

    private bool MatchesSensitivePath(string arguments, string[] argumentNames)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            foreach (var name in argumentNames)
            {
                if (!document.RootElement.TryGetProperty(name, out var value) ||
                    value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var target = value.GetString();
                if (string.IsNullOrWhiteSpace(target))
                    continue;

                if (_sensitivePaths.Any(pattern => SensitivePathMatcher.Matches(pattern, target)))
                    return true;
            }
        }
        catch (JsonException)
        {
            // Malformed arguments are handled by the tool itself; do not deny here.
        }

        return false;
    }

    private bool IsDenyListMatch(string arguments)
    {
        var subject = GetMatchSubject(arguments);
        return _denyRules.Any(rule => IsMatch(subject, rule));
    }

    private static string GetMatchSubject(string arguments)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments);
            if (document.RootElement.TryGetProperty("command", out var command) &&
                command.ValueKind == JsonValueKind.String)
            {
                return Normalize(command.GetString() ?? string.Empty);
            }
        }
        catch (JsonException)
        {
            // Malformed arguments are handled by the tool; evaluate the original value below.
        }

        return Normalize(arguments);
    }

    private static bool IsMatch(string subject, DenyRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Pattern))
            return false;

        var pattern = Normalize(rule.Pattern);
        return rule.Mode switch
        {
            DenyMatchMode.Exact => string.Equals(subject, pattern, StringComparison.Ordinal),
            DenyMatchMode.Glob => Regex.IsMatch(subject, GlobToRegex(pattern), RegexOptions.CultureInvariant),
            DenyMatchMode.Regex => Regex.IsMatch(subject, rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            _ => false
        };
    }

    private static string Normalize(string value) => Regex.Replace(value.Trim(), "\\s+", " ").ToLowerInvariant();

    private static string GlobToRegex(string pattern) => "\\A" +
        Regex.Escape(pattern).Replace("\\*", ".*") + "\\z";
}
