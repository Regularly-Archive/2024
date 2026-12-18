using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace InsightaAI.Agent.Security;

/// <summary>
/// Assigns stable, numbered placeholders to secret values: the same value always maps to the
/// same placeholder within the table's lifetime, so the model can keep referring to a secret
/// consistently across tool calls and turns without ever seeing the value itself.
/// </summary>
/// <remarks>
/// <para>
/// The table is owned by <see cref="SecretRedactionPipeline"/> (an agent-scoped singleton), so
/// placeholders stay stable for the whole agent session. It is bounded: once capacity is reached
/// the table resets and numbering drifts — harmless, because the mapping is strictly one-way and
/// placeholders are never restored to secrets (unlike magpie's mask/restore proxy, our pipeline
/// keeps secrets out of the model context entirely).
/// </para>
/// <para>
/// Placeholder format: <c>[REDACTED_{CATEGORY}_{N}]</c> where CATEGORY mirrors the redaction
/// finding category (e.g. SENSITIVE_KEY, CONNECTION_STRING) and N is the per-value stable number.
/// </para>
/// </remarks>
public sealed class SecretAliasTable
{
    private const int MaxEntries = 8192;

    private static readonly Regex UnsafeCategoryChars = new("[^A-Z0-9_]", RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private int _counter;

    /// <summary>Returns the stable placeholder for <paramref name="value"/>, registering it on first sight.</summary>
    public string GetOrCreate(string value, string category)
    {
        if (string.IsNullOrEmpty(value))
            return SecretRedactionRules.Replacement;

        // A placeholder is not a secret: later redactors in the pipeline must never re-redact one
        // (chain redaction would drift the number and corrupt the model's reference).
        if (SecretRedactionRules.ContainsRedactionPlaceholder(value))
            return value;

        if (_entries.Count >= MaxEntries)
            _entries.Clear();

        var entry = _entries.GetOrAdd(
            value,
            _ => new Entry(SanitizeCategory(category), Interlocked.Increment(ref _counter)));

        return $"[REDACTED_{entry.Category}_{entry.Number}]";
    }

    private static string SanitizeCategory(string category)
    {
        var sanitized = UnsafeCategoryChars.Replace(category.ToUpperInvariant(), string.Empty);
        return sanitized.Length == 0 ? "SECRET" : sanitized;
    }

    private readonly record struct Entry(string Category, int Number);
}
