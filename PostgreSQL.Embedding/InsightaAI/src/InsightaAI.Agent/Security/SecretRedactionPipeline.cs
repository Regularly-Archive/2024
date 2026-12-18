namespace InsightaAI.Agent.Security;

/// <summary>Runs format-specific and generic redactors in a deterministic order.</summary>
public sealed class SecretRedactionPipeline : ISecretRedactor
{
    private readonly IReadOnlyList<ISecretRedactor> _redactors;

    // Agent-scoped singleton: the alias table survives across tool calls and turns so that the
    // same secret value always maps to the same numbered placeholder within a session.
    private readonly SecretAliasTable _aliasTable;

    public SecretRedactionPipeline(IEnumerable<ISecretRedactor> redactors, SecretAliasTable? aliasTable = null)
    {
        ArgumentNullException.ThrowIfNull(redactors);
        _redactors = redactors.ToArray();
        _aliasTable = aliasTable ?? new SecretAliasTable();
    }

    /// <summary>
    /// Builds the default pipeline; custom value-shape rules (security.redact_rules) run first,
    /// before the built-in key-driven redactors.
    /// </summary>
    public static SecretRedactionPipeline CreateDefault(
        IReadOnlyList<CustomRedactRule>? customRules = null)
    {
        var builtIn = new ISecretRedactor[]
        {
            new JsonSecretRedactor(),
            new XmlSecretRedactor(),
            new KeyValueSecretRedactor(),
            new ConnectionStringSecretRedactor(),
            new GenericSecretRedactor()
        };

        if (customRules is not { Count: > 0 })
            return new SecretRedactionPipeline(builtIn);

        // The custom redactor must share the pipeline's alias table: same value → same placeholder.
        var table = new SecretAliasTable();
        return new SecretRedactionPipeline(
            [new CustomSecretRedactor(customRules, table), .. builtIn],
            table);
    }

    public RedactionResult Redact(string content, RedactionContext context)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(context);

        context = context with { AliasTable = context.AliasTable ?? _aliasTable };

        var currentContent = content;
        var redactionCount = 0;
        var findings = new List<RedactionFinding>();

        foreach (var redactor in _redactors)
        {
            var result = redactor.Redact(currentContent, context);
            currentContent = result.Content;
            redactionCount += result.RedactionCount;
            findings.AddRange(result.Findings);
        }

        return new RedactionResult
        {
            Content = currentContent,
            WasRedacted = redactionCount > 0,
            RedactionCount = redactionCount,
            Findings = findings
        };
    }
}
