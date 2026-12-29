using System.Text.RegularExpressions;

namespace InsightaAI.Agent.Security;

/// <summary>
/// Applies user-defined value-shape rules before the built-in key-driven redactors run. Each hit
/// becomes a numbered placeholder via the shared alias table, so the same secret always keeps the
/// same placeholder across calls and turns.
/// </summary>
internal sealed class CustomSecretRedactor : ISecretRedactor
{
    private readonly IReadOnlyList<(string Name, Regex Pattern)> _rules;
    private readonly SecretAliasTable _aliases;

    public CustomSecretRedactor(IReadOnlyList<CustomRedactRule> rules, SecretAliasTable aliases)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _aliases = aliases;
        _rules = rules.Select(rule => (rule.Name, Compile(rule))).ToArray();
    }

    public RedactionResult Redact(string content, RedactionContext context)
    {
        var aliases = context.AliasTable ?? _aliases;
        var current = content;
        var findings = new List<RedactionFinding>();

        foreach (var (name, pattern) in _rules)
        {
            current = pattern.Replace(current, match =>
            {
                // Placeholders produced by an earlier rule are display text, not secrets.
                if (SecretRedactionRules.ContainsRedactionPlaceholder(match.Value))
                    return match.Value;

                // Tiny spans are fragments (magpie's minCustomLen idea): masking them mangles
                // text without protecting anything. Regex rules are the exposure window here;
                // prefix rules already require an 8+ char tail.
                if (match.Length < 4)
                    return match.Value;

                findings.Add(new RedactionFinding(name.ToLowerInvariant(), null));
                return SecretRedactionRules.Placeholder(aliases, name, match.Value);
            });
        }

        return findings.Count == 0
            ? SecretRedactionRules.NoChange(content)
            : new RedactionResult
            {
                Content = current,
                WasRedacted = true,
                RedactionCount = findings.Count,
                Findings = findings
            };
    }

    private static Regex Compile(CustomRedactRule rule)
    {
        // magpie §1.2: prefix rules require the token-shaped tail to run at least 8 chars, so a
        // bare prefix in prose or a "sk-1" substring inside "task-123" does not redact. The
        // lookbehind additionally rejects prefixes glued to a preceding identifier character:
        // kebab-case names like "ask-dock-state" would otherwise satisfy "sk-" + an 8-char tail
        // ("dock-state") and get mangled (live sample 2026-12-29: a test file name was redacted
        // mid-name). Real secrets follow quotes, whitespace, ':' or '=' — never an alphanumeric.
        var source = rule.Mode == CustomRedactMode.Prefix
            ? "(?<![A-Za-z0-9])" + Regex.Escape(rule.Pattern) + "[A-Za-z0-9_\\-]{8,}"
            : rule.Pattern;

        return new Regex(source, RegexOptions.Compiled | RegexOptions.CultureInvariant);
    }
}
