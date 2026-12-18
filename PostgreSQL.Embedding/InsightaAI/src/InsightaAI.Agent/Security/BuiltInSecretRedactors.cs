using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace InsightaAI.Agent.Security;

internal static class SecretRedactionRules
{
    public const string Replacement = "[REDACTED]";

    /// <summary>
    /// Detects any secret-redaction placeholder: the legacy constant and the numbered family
    /// (REDACTED_CATEGORY_N wrapped in square brackets) alike, so tools can refuse writing
    /// redacted display text back to files regardless of its exact shape.
    /// </summary>
    public static bool ContainsRedactionPlaceholder(string value) =>
        value.Contains("[REDACTED", StringComparison.Ordinal);

    /// <summary>
    /// Builds a per-value stable placeholder via the shared alias table; the same secret value
    /// always maps to the same placeholder so the model can reference it consistently.
    /// </summary>
    public static string Placeholder(SecretAliasTable aliases, string category, string value) =>
        aliases.GetOrCreate(value, category);

    public static bool IsSensitiveKey(string key)
    {
        var normalized = Regex.Replace(key, "[^a-z0-9]", "", RegexOptions.IgnoreCase).ToLowerInvariant();
        return normalized is "password" or "pwd" or "secret" or "secretkey" or "token" or "key" or "apikey" or
            "accesstoken" or "clientsecret" or "privatekey" or "connectionstring" ||
            normalized.EndsWith("password", StringComparison.Ordinal) ||
            normalized.EndsWith("secret", StringComparison.Ordinal) ||
            normalized.EndsWith("token", StringComparison.Ordinal) ||
            normalized.EndsWith("apikey", StringComparison.Ordinal);
    }

    public static bool IsConnectionStringKey(string key) =>
        Regex.Replace(key, "[^a-z0-9]", "", RegexOptions.IgnoreCase).ToLowerInvariant()
            .Contains("connectionstring", StringComparison.Ordinal);

    private static readonly Regex IdentifierLikeValue = new(
        "\\A[A-Za-z_][A-Za-z_.]*\\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// Identifier-shaped values (for example <c>CancellationToken = cancellationToken,</c> or
    /// <c>"token": "ct"</c>) are code symbols, not secret literals. Digits are deliberately
    /// excluded so config passwords like "abc123" stay redacted; letter-only weak passwords
    /// (e.g. "supersecret") leak through by design — accepted trade-off, see design doc §11.4.
    /// </summary>
    public static bool IsIdentifierLike(string value) =>
        IdentifierLikeValue.IsMatch(value.Trim().Trim('"', '\'', ',', ';'));

    public static RedactionResult NoChange(string content) => new() { Content = content };

    public static RedactionResult Changed(string content, string category, string? location, int count = 1) => new()
    {
        Content = content,
        WasRedacted = true,
        RedactionCount = count,
        Findings = [new RedactionFinding(category, location)]
    };
}

internal sealed class JsonSecretRedactor : ISecretRedactor
{
    public RedactionResult Redact(string content, RedactionContext context)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(content);
        }
        catch (JsonException)
        {
            return SecretRedactionRules.NoChange(content);
        }

        if (node == null)
            return SecretRedactionRules.NoChange(content);

        var findings = new List<RedactionFinding>();
        var aliases = context.AliasTable ?? new SecretAliasTable();
        RedactNode(node, "", findings, aliases);
        return findings.Count == 0
            ? SecretRedactionRules.NoChange(content)
            : new RedactionResult
            {
                Content = node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                WasRedacted = true,
                RedactionCount = findings.Count,
                Findings = findings
            };
    }

    private static void RedactNode(JsonNode node, string path, List<RedactionFinding> findings, SecretAliasTable aliases)
    {
        if (node is JsonObject obj)
        {
            foreach (var property in obj.ToList())
            {
                var propertyPath = string.IsNullOrEmpty(path) ? property.Key : $"{path}:{property.Key}";
                if (property.Value is JsonValue value && value.TryGetValue<string>(out var text) &&
                    SecretRedactionRules.IsSensitiveKey(property.Key) &&
                    !SecretRedactionRules.IsIdentifierLike(text))
                {
                    // Identifier-like values ("token": "ct") are symbols, not secret literals.
                    obj[property.Key] = SecretRedactionRules.IsConnectionStringKey(property.Key)
                        ? ConnectionStringSecretRedactor.RedactConnectionString(text, findings, propertyPath, aliases)
                        : SecretRedactionRules.Placeholder(aliases, "sensitive_key", text);
                    if (!SecretRedactionRules.IsConnectionStringKey(property.Key))
                        findings.Add(new RedactionFinding("sensitive_key", propertyPath));
                    continue;
                }

                if (property.Value != null)
                    RedactNode(property.Value, propertyPath, findings, aliases);
            }
        }
        else if (node is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                if (array[index] != null)
                    RedactNode(array[index]!, $"{path}[{index}]", findings, aliases);
            }
        }
    }
}

internal sealed class XmlSecretRedactor : ISecretRedactor
{
    private static readonly Regex SensitiveElement = new(
        "(?<prefix><(?<key>[A-Za-z_][A-Za-z0-9_.:-]*)\\b[^>]*>)(?<value>[^<\\r\\n]*)(?<suffix></\\k<key>[ \\t]*>)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex KeyValueElement = new(
        "<(?<element>[A-Za-z_][A-Za-z0-9_.:-]*)(?=[^>]*\\b(?:key|name)[ \\t]*=[ \\t]*\\\"(?<key>[^\\\"]+)\\\")(?=[^>]*\\bvalue[ \\t]*=[ \\t]*\\\"(?<value>[^\\\"]*)\\\")[^>]*>",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public RedactionResult Redact(string content, RedactionContext context)
    {
        XDocument document;
        try
        {
            document = XDocument.Parse(content, LoadOptions.PreserveWhitespace);
        }
        catch (System.Xml.XmlException)
        {
            return RedactFragments(content, context);
        }

        var findings = new List<RedactionFinding>();
        var aliases = context.AliasTable ?? new SecretAliasTable();
        foreach (var element in document.Root?.DescendantsAndSelf() ?? [])
        {
            if (SecretRedactionRules.IsSensitiveKey(element.Name.LocalName) &&
                !SecretRedactionRules.IsIdentifierLike(element.Value))
            {
                var originalValue = element.Value;
                element.Value = SecretRedactionRules.Placeholder(aliases, "sensitive_key", originalValue);
                findings.Add(new RedactionFinding("sensitive_key", element.Name.LocalName));
                continue;
            }

            var key = element.Attributes().FirstOrDefault(attribute =>
                attribute.Name.LocalName.Equals("key", StringComparison.OrdinalIgnoreCase) ||
                attribute.Name.LocalName.Equals("name", StringComparison.OrdinalIgnoreCase))?.Value;
            var value = element.Attributes().FirstOrDefault(attribute =>
                attribute.Name.LocalName.Equals("value", StringComparison.OrdinalIgnoreCase));
            if (key != null && value != null && SecretRedactionRules.IsSensitiveKey(key) &&
                !SecretRedactionRules.IsIdentifierLike(value.Value))
            {
                var originalValue = value.Value;
                value.Value = SecretRedactionRules.IsConnectionStringKey(key)
                    ? ConnectionStringSecretRedactor.RedactConnectionString(originalValue, findings, key, aliases)
                    : SecretRedactionRules.Placeholder(aliases, "sensitive_key", originalValue);
                if (!SecretRedactionRules.IsConnectionStringKey(key))
                    findings.Add(new RedactionFinding("sensitive_key", key));
            }
        }

        return findings.Count == 0
            ? SecretRedactionRules.NoChange(content)
            : new RedactionResult
            {
                Content = document.ToString(SaveOptions.DisableFormatting),
                WasRedacted = true,
                RedactionCount = findings.Count,
                Findings = findings
            };
    }

    private static RedactionResult RedactFragments(string content, RedactionContext context)
    {
        var findings = new List<RedactionFinding>();
        var aliases = context.AliasTable ?? new SecretAliasTable();
        var redacted = SensitiveElement.Replace(content, match =>
        {
            var key = match.Groups["key"].Value;
            var originalValue = match.Groups["value"].Value;
            if (!SecretRedactionRules.IsSensitiveKey(key) || SecretRedactionRules.IsConnectionStringKey(key) ||
                SecretRedactionRules.IsIdentifierLike(originalValue))
                return match.Value;

            findings.Add(new RedactionFinding("sensitive_key", key));
            return match.Groups["prefix"].Value
                + SecretRedactionRules.Placeholder(aliases, "sensitive_key", originalValue)
                + match.Groups["suffix"].Value;
        });

        redacted = KeyValueElement.Replace(redacted, match =>
        {
            var key = match.Groups["key"].Value;
            var originalValue = match.Groups["value"].Value;
            if (!SecretRedactionRules.IsSensitiveKey(key) || SecretRedactionRules.IsConnectionStringKey(key) ||
                SecretRedactionRules.IsIdentifierLike(originalValue))
                return match.Value;

            findings.Add(new RedactionFinding("sensitive_key", key));
            return Regex.Replace(match.Value, "(?<=\\bvalue[ \\t]*=[ \\t]*\\\")[^\\\"]*",
                _ => SecretRedactionRules.Placeholder(aliases, "sensitive_key", originalValue),
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        });

        return findings.Count == 0
            ? SecretRedactionRules.NoChange(content)
            : new RedactionResult
            {
                Content = redacted,
                WasRedacted = true,
                RedactionCount = findings.Count,
                Findings = findings
            };
    }
}

internal sealed class KeyValueSecretRedactor : ISecretRedactor
{
    private static readonly Regex SensitiveLine = new(
        "(?m)^(?<prefix>[ \\t]*(?:\\d+[ \\t]+)?(?:-[ \\t]*)?(?:\\\"(?<quotedKey>[A-Za-z_][A-Za-z0-9_.-]*)\\\"|(?<key>[A-Za-z_][A-Za-z0-9_.-]*))[ \\t]*[:=][ \\t]*)(?<value>[^\\r\\n]*)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex QuotedJsonProperty = new(
        "\\\"(?<key>[A-Za-z_][A-Za-z0-9_.-]*)\\\"[ \\t]*:[ \\t]*\\\"(?<value>(?:\\\\.|[^\\\"\\\\])*)\\\"",
        RegexOptions.CultureInvariant);

    private static readonly Regex JsonStringValue = new(
        "^\\\"(?:\\\\.|[^\\\"\\\\])*\\\"(?<suffix>.*)$",
        RegexOptions.CultureInvariant);

    public RedactionResult Redact(string content, RedactionContext context)
    {
        var findings = new List<RedactionFinding>();
        var aliases = context.AliasTable ?? new SecretAliasTable();
        var lineEnding = ResolveOutputLineEnding(DetectLineEndingStyle(content));
        var redacted = SensitiveLine.Replace(NormalizeLineEndings(content), match =>
        {
            var key = match.Groups["quotedKey"].Success
                ? match.Groups["quotedKey"].Value
                : match.Groups["key"].Value;
            if (!SecretRedactionRules.IsSensitiveKey(key))
                return match.Value;

            // 代码表达式守卫：值以 "{" 开头（JSX key={item.id}、对象字面量等）不可能是密钥字面量，
            // 且行号前缀（read_file 输出）会把行中属性误投影为行首键值对，跳过避免污染源码。
            // 跳过时仍对行内引号键值对递归脱敏（token: {"client_secret": "x"}），review m3。
            var rawValue = match.Groups["value"].Value;
            if (rawValue.TrimStart().StartsWith('{'))
                return match.Groups["prefix"].Value + ReplaceQuotedJsonValues(rawValue, findings, aliases);

            // Identifier-like values (token = ct, / CancellationToken = cancellationToken,)
            // are code symbols, not secret literals.
            if (SecretRedactionRules.IsIdentifierLike(rawValue))
                return match.Value;

            if (SecretRedactionRules.IsConnectionStringKey(key))
                return match.Groups["prefix"].Value + ConnectionStringSecretRedactor.RedactConnectionString(
                    match.Groups["value"].Value, findings, key, aliases);

            findings.Add(new RedactionFinding("sensitive_key", key));
            return match.Groups["prefix"].Value + CreateReplacementValue(
                match.Groups["value"].Value,
                match.Groups["quotedKey"].Success,
                aliases);
        });

        redacted = ReplaceQuotedJsonValues(redacted, findings, aliases);

        redacted = ApplyLineEnding(redacted, lineEnding);

        return findings.Count == 0
            ? SecretRedactionRules.NoChange(content)
            : new RedactionResult
            {
                Content = redacted,
                WasRedacted = true,
                RedactionCount = findings.Count,
                Findings = findings
            };
    }

    private static string NormalizeLineEndings(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n");

    /// <summary>
    /// Masks quoted "sensitive-key": "value" pairs inside an arbitrary span. Shared by the
    /// top-level pass and the '{'-prefixed-line guard so nested objects like
    /// token: {"client_secret": "x"} are masked too instead of skipped whole (review m3).
    /// </summary>
    private static string ReplaceQuotedJsonValues(string text, List<RedactionFinding> findings, SecretAliasTable aliases) =>
        QuotedJsonProperty.Replace(text, match =>
        {
            var key = match.Groups["key"].Value;
            if (!SecretRedactionRules.IsSensitiveKey(key) || SecretRedactionRules.IsConnectionStringKey(key))
                return match.Value;

            var originalValue = match.Groups["value"].Value;
            if (SecretRedactionRules.IsIdentifierLike(originalValue))
                return match.Value;

            findings.Add(new RedactionFinding("sensitive_key", key));
            return $"\"{key}\": \"{SecretRedactionRules.Placeholder(aliases, "sensitive_key", originalValue)}\"";
        });

    private static string CreateReplacementValue(string value, bool quotedJsonKey, SecretAliasTable aliases)
    {
        if (!quotedJsonKey)
            return SecretRedactionRules.Placeholder(aliases, "sensitive_key", value);

        var match = JsonStringValue.Match(value);
        return match.Success
            ? $"\"{SecretRedactionRules.Placeholder(aliases, "sensitive_key", value)}\"{match.Groups["suffix"].Value}"
            : SecretRedactionRules.Placeholder(aliases, "sensitive_key", value);
    }

    private static string ApplyLineEnding(string text, string lineEnding) => text.Replace("\n", lineEnding);

    private static string ResolveOutputLineEnding(LineEndingStyle original) => original switch
    {
        LineEndingStyle.CrLf => "\r\n",
        LineEndingStyle.Lf => "\n",
        LineEndingStyle.Mixed or LineEndingStyle.Unknown => Environment.NewLine,
        _ => Environment.NewLine
    };

    private static LineEndingStyle DetectLineEndingStyle(string text)
    {
        var hasCrLf = text.Contains("\r\n", StringComparison.Ordinal);
        var hasLf = text.Replace("\r\n", "", StringComparison.Ordinal).Contains('\n');
        if (hasCrLf && hasLf)
            return LineEndingStyle.Mixed;
        if (hasCrLf)
            return LineEndingStyle.CrLf;
        if (hasLf)
            return LineEndingStyle.Lf;
        return LineEndingStyle.Unknown;
    }

    private enum LineEndingStyle { CrLf, Lf, Mixed, Unknown }
}

internal sealed class ConnectionStringSecretRedactor : ISecretRedactor
{
    private static readonly Regex SecretSegment = new(
        "(?<prefix>\\b(?:password|pwd|access\\s*token|client\\s*secret)\\s*=\\s*)(?<value>\"[^\"]*\"|'[^']*'|[^;\"'\\r\\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public RedactionResult Redact(string content, RedactionContext context)
    {
        var findings = new List<RedactionFinding>();
        var redacted = RedactConnectionString(content, findings, null, context.AliasTable ?? new SecretAliasTable());
        return findings.Count == 0
            ? SecretRedactionRules.NoChange(content)
            : new RedactionResult
            {
                Content = redacted,
                WasRedacted = true,
                RedactionCount = findings.Count,
                Findings = findings
            };
    }

    internal static string RedactConnectionString(
        string content, List<RedactionFinding> findings, string? location, SecretAliasTable aliases) =>
        SecretSegment.Replace(content, match =>
        {
            // 剥掉捕获组带来的引号，让同一密码在 JSON（带引号）与 INI（裸值）两种载体里拿到同一占位符。
            var secret = match.Groups["value"].Value.Trim('"', '\'');
            findings.Add(new RedactionFinding("connection_string", location));
            return match.Groups["prefix"].Value + SecretRedactionRules.Placeholder(aliases, "connection_string", secret);
        });
}

internal sealed class GenericSecretRedactor : ISecretRedactor
{
    private static readonly Regex PrivateKeyBlock = new(
        "-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----(?:.|\\n|\\r)*?-----END (?:[A-Z0-9 ]+ )?PRIVATE KEY-----",
        RegexOptions.CultureInvariant);
    private static readonly Regex UriPassword = new(
        "(?<prefix>[a-z][a-z0-9+.-]*://[^\\s/:@]+:)(?<secret>[^@\\s/]+)(?<suffix>@)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public RedactionResult Redact(string content, RedactionContext context)
    {
        var findings = new List<RedactionFinding>();
        var aliases = context.AliasTable ?? new SecretAliasTable();
        var redacted = PrivateKeyBlock.Replace(content, match =>
        {
            findings.Add(new RedactionFinding("private_key", null));
            return SecretRedactionRules.Placeholder(aliases, "private_key", match.Value);
        });
        redacted = UriPassword.Replace(redacted, match =>
        {
            var secret = match.Groups["secret"].Value;
            findings.Add(new RedactionFinding("uri_password", null));
            return match.Groups["prefix"].Value
                + SecretRedactionRules.Placeholder(aliases, "uri_password", secret)
                + match.Groups["suffix"].Value;
        });

        return findings.Count == 0
            ? SecretRedactionRules.NoChange(content)
            : new RedactionResult
            {
                Content = redacted,
                WasRedacted = true,
                RedactionCount = findings.Count,
                Findings = findings
            };
    }
}
