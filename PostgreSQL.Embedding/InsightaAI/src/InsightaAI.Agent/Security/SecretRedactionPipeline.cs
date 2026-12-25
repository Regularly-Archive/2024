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

        // Key-shape rules (json/xml/key-value/connection-string) constantly trip on code files
        // (C# object initializers like "CancellationToken = cancellationToken,"). Value-shape
        // rules (custom + generic, e.g. PEM blocks and URI passwords) still apply there.
        var skipKeyShapedRules = IsCodePath(context.SourcePath);

        var currentContent = content;
        var redactionCount = 0;
        var findings = new List<RedactionFinding>();

        foreach (var redactor in _redactors)
        {
            if (skipKeyShapedRules && redactor is not (CustomSecretRedactor or GenericSecretRedactor))
                continue;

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

    /// <summary>
    /// Code extensions whose files never carry config-style key-value pairs. Deliberately
    /// excludes .json/.yaml/.xml/.ini/.env — structured formats the key-driven redactors target;
    /// "is it code" stays a filename-based judgement, not a fuzzy content classification.
    /// </summary>
    private static bool IsCodePath(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;

        return Path.GetExtension(sourcePath).ToLowerInvariant() switch
        {
            ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".py" or ".java" or ".go" or ".rs" or
            ".rb" or ".php" or ".c" or ".h" or ".cpp" or ".hpp" or ".swift" or ".kt" or ".scala" or
            ".m" or ".mm" or ".dart" or ".lua" or ".sql" or ".sh" or ".ps1" or ".psm1" or
            ".bat" or ".cmd" => true,
            _ => false
        };
    }
}
