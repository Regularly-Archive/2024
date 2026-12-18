namespace InsightaAI.Agent.Security;

/// <summary>
/// User-defined value-shape redaction rule (security.redact_rules): matches secret-shaped
/// substrings regardless of the surrounding key names. Hits become numbered placeholders whose
/// category mirrors <see cref="Name"/> (e.g. name "openai_key" → [REDACTED_OPENAI_KEY_1]).
/// </summary>
public sealed record CustomRedactRule(string Name, string Pattern, CustomRedactMode Mode);

public enum CustomRedactMode
{
    /// <summary><see cref="CustomRedactRule.Pattern"/> is a literal value prefix; the rule matches
    /// the prefix plus the token-ish run that follows it (word chars and hyphens).</summary>
    Prefix,

    /// <summary><see cref="CustomRedactRule.Pattern"/> is a regular expression matched against
    /// content substrings.</summary>
    Regex
}
