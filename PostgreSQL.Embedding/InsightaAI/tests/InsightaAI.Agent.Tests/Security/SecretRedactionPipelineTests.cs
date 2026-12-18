using InsightaAI.Agent.Security;
using System.Text.RegularExpressions;

namespace InsightaAI.Agent.Tests.Security;

public sealed class SecretRedactionPipelineTests
{
    private readonly ISecretRedactor _redactor = SecretRedactionPipeline.CreateDefault();

    [Fact]
    public void Redact_JsonConfiguration_PreservesNonSensitiveFields()
    {
        const string secret = "database-password";
        var result = _redactor.Redact(
            $$"""{ "ConnectionStrings": { "Main": "Host=db;Database=app;Password={{secret}}" }, "Logging": { "Level": "Information" } }""",
            new RedactionContext { ToolName = "read_file", SourcePath = "appsettings.json", Format = SecretContentFormat.Json });

        Assert.True(result.WasRedacted);
        Assert.DoesNotContain(secret, result.Content);
        Assert.Contains("Host=db", result.Content);
        Assert.Contains("Database=app", result.Content);
        Assert.Contains("Information", result.Content);
    }

    [Theory]
    [InlineData("DB_PASSWORD=super-secret")]
    [InlineData("SECRET_KEY=super-secret")]
    [InlineData("     3\tAPI_KEY=super-secret")]
    [InlineData("password: super-secret")]
    [InlineData("key: super-secret")]
    [InlineData("auth:\n  token: super-secret")]
    [InlineData("     4\t  token: super-secret")]
    [InlineData("<Password>super-secret</Password>")]
    [InlineData("postgresql://app:super-secret@db.example/app")]
    public void Redact_TextFormats_RemovesSecretValues(string content)
    {
        var result = _redactor.Redact(
            content,
            new RedactionContext { ToolName = "bash", Format = SecretContentFormat.PlainText });

        Assert.True(result.WasRedacted);
        Assert.DoesNotContain("super-secret", result.Content);
        Assert.Contains("[REDACTED_", result.Content);
    }

    [Fact]
    public void Redact_PrivateKeyBlock_RemovesEntirePayload()
    {
        const string privateKey = "-----BEGIN PRIVATE KEY-----\nsecret-key-material\n-----END PRIVATE KEY-----";
        var result = _redactor.Redact(
            privateKey,
            new RedactionContext { ToolName = "bash", Format = SecretContentFormat.PlainText });

        Assert.DoesNotContain("secret-key-material", result.Content);
        Assert.StartsWith("[REDACTED_PRIVATE_KEY_", result.Content);
    }

    [Fact]
    public void Redact_ReadFileLineNumberedJson_RemovesSensitiveValues()
    {
        const string apiKey = "runtime-api-key";
        const string password = "runtime-password";
        var lineNumberedContent = $$"""
            File: D:\\test\\config.json
            Lines: 0-4 of 4
            ---
                 0\t{
                 1\t  "apiKey": "{{apiKey}}",
                 2\t  "database": { "password": "{{password}}" }
                 3\t}
            """.Replace("\\t", "\t", StringComparison.Ordinal);

        var result = _redactor.Redact(
            lineNumberedContent,
            new RedactionContext { ToolName = "read_file", SourcePath = "D:\\test\\config.json", Format = SecretContentFormat.Json });

        Assert.DoesNotContain(apiKey, result.Content);
        Assert.DoesNotContain(password, result.Content);
        Assert.Contains("\"apiKey\": \"[REDACTED_SENSITIVE_KEY_1]\",", result.Content);
        Assert.Contains("\"password\": \"[REDACTED_SENSITIVE_KEY_2]\"", result.Content);
    }

    [Fact]
    public void Redact_ReadFileLineNumberedXml_RemovesSensitiveValues()
    {
        const string apiPassword = "runtime-api-password";
        const string authToken = "runtime-auth-token";
        var lineNumberedContent = $$"""
            File: D:\\test\\settings.xml
            Lines: 0-4 of 4
            ---
                 0\t<settings>
                 1\t  <add key="ApiPassword" value="{{apiPassword}}" />
                 2\t  <AuthToken>{{authToken}}</AuthToken>
                 3\t</settings>
            """.Replace("\\t", "\t", StringComparison.Ordinal);

        var result = _redactor.Redact(
            lineNumberedContent,
            new RedactionContext { ToolName = "read_file", SourcePath = "D:\\test\\settings.xml", Format = SecretContentFormat.Xml });

        Assert.DoesNotContain(apiPassword, result.Content);
        Assert.DoesNotContain(authToken, result.Content);
        Assert.Contains("[REDACTED_", result.Content);
    }

    /// <summary>
    /// 代码表达式守卫：值以 "{" 开头（JSX key={item.id}、对象字面量）不是密钥字面量，
    /// 即使 key 命中敏感名单（"key"）也不得脱敏，避免污染源码展示。
    /// </summary>
    [Theory]
    [InlineData("key={item.id}")]
    [InlineData("     12\tkey={item.id}")]          // read_file 行号前缀 + tab
    [InlineData("  <Option key={option.value} />")] // 行首缩进的 JSX 属性
    [InlineData("SessionKey = { get; set; }")]      // C# 属性
    [InlineData("key = { a: 1, b: 2 }")]            // 带空格的对象字面量
    public void Redact_CodeExpressionValues_NotRedacted(string content)
    {
        var result = _redactor.Redact(
            content,
            new RedactionContext { ToolName = "read_file", Format = SecretContentFormat.PlainText });

        Assert.False(result.WasRedacted);
        Assert.Equal(content, result.Content);
    }

    [Fact]
    public void Redact_BraceGuardedLine_Still_Masks_Inner_Quoted_Pairs()
    {
        var result = _redactor.Redact(
            "token: {\"client_secret\": \"super-secret-99\", \"note\": \"plain\"}",
            new RedactionContext { ToolName = "bash", Format = SecretContentFormat.PlainText });

        // Review m3: the brace guard keeps the object shape but must still mask quoted
        // sensitive pairs nested inside, while non-sensitive fields stay untouched.
        Assert.Contains("client_secret", result.Content);
        Assert.DoesNotContain("super-secret-99", result.Content);
        Assert.Contains("\"note\": \"plain\"", result.Content);
    }

    [Fact]
    public void Redact_ReadFileWindowsLineNumberedKeyValue_RemovesSensitiveValues()
    {
        const string apiKey = "runtime-api-key";
        const string token = "runtime-token";
        var lineNumberedContent =
            $"File: D:\\test\\app.yaml\r\nLines: 0-3 of 3\r\n---\r\n     0\tAPI_KEY={apiKey}\r\n     1\t  token: {token}\r\n";

        var result = _redactor.Redact(
            lineNumberedContent,
            new RedactionContext { ToolName = "read_file", SourcePath = "D:\\test\\app.yaml", Format = SecretContentFormat.Yaml });

        Assert.DoesNotContain(apiKey, result.Content);
        Assert.DoesNotContain(token, result.Content);
        Assert.Contains("[REDACTED_", result.Content);
        Assert.Contains("\r\n", result.Content);
    }


    /// <summary>
    /// OAuth token/meta 落盘格式必须过脱敏管道：模型/桌面不得看到 access_token、refresh_token、client_secret。
    /// 覆盖 JSON 与带行号的 read_file 形态。
    /// </summary>
    [Theory]
    [InlineData(SecretContentFormat.Json)]
    [InlineData(SecretContentFormat.PlainText)]
    public void Redact_McpOAuthTokenFile_RemovesAllSecretValues(SecretContentFormat format)
    {
        const string access = "oauth-access-token-value";
        const string refresh = "oauth-refresh-token-value";
        var content = $"{{\"token_type\":\"Bearer\",\"access_token\":\"{access}\",\"refresh_token\":\"{refresh}\",\"expires_in\":3600,\"scope\":\"mcp_all\",\"obtained_at\":\"2026-12-08T02:00:00Z\"}}";

        var result = _redactor.Redact(
            content,
            new RedactionContext { ToolName = "read_file", SourcePath = "~/.insighta/mcp/datadog/oauth-tokens.json", Format = format });

        Assert.True(result.WasRedacted);
        Assert.DoesNotContain(access, result.Content);
        Assert.DoesNotContain(refresh, result.Content);
        Assert.Contains("[REDACTED_", result.Content);
        Assert.Contains("Bearer", result.Content);
        Assert.Contains("mcp_all", result.Content);
    }

    [Fact]
    public void Redact_McpOAuthMetaFile_RemovesClientSecret()
    {
        const string clientSecret = "oauth-client-secret-value";
        var lineNumbered =
            "File: ~/.insighta/mcp/datadog/oauth-meta.json\r\n" +
            "Lines: 0-3 of 5\r\n---\r\n" +
            "     0\t{\r\n" +
            "     1\t  \"client_id\": \"public-client\",\r\n" +
            $"     2\t  \"client_secret\": \"{clientSecret}\",\r\n" +
            "     3\t  \"redirect_port\": 53123\r\n" +
            "     4\t}\r\n";

        var result = _redactor.Redact(
            lineNumbered,
            new RedactionContext { ToolName = "read_file", SourcePath = "~/.insighta/mcp/datadog/oauth-meta.json", Format = SecretContentFormat.Json });

        Assert.DoesNotContain(clientSecret, result.Content);
        Assert.Contains("[REDACTED_", result.Content);
        Assert.Contains("public-client", result.Content);
        Assert.Contains("53123", result.Content);
    }

    [Fact]
    public void Redact_SameSecretAcrossFormats_GetsSamePlaceholder()
    {
        var viaJson = _redactor.Redact(
            "{ \"apiKey\": \"shared-secret-value\" }",
            new RedactionContext { ToolName = "read_file", SourcePath = "a.json", Format = SecretContentFormat.Json });
        var viaUri = _redactor.Redact(
            "postgresql://app:shared-secret-value@db.example/app",
            new RedactionContext { ToolName = "bash", Format = SecretContentFormat.PlainText });

        var placeholder = ExtractPlaceholder(viaJson.Content);
        Assert.NotEmpty(placeholder);
        Assert.Contains(placeholder, viaUri.Content);
    }

    [Fact]
    public void Redact_DifferentSecretValues_GetDistinctNumberedPlaceholders()
    {
        var result = _redactor.Redact(
            "apiKey: secret-one\npwd: secret-two",
            new RedactionContext { ToolName = "read_file", Format = SecretContentFormat.PlainText });

        var distinct = Regex.Matches(result.Content, @"\[REDACTED_[A-Z0-9_]+\]")
            .Select(match => match.Value).Distinct().ToList();
        Assert.Equal(2, distinct.Count);
    }

    [Fact]
    public void Redact_CodeFilePath_SkipsKeyShapedRules()
    {
        var result = _redactor.Redact(
            "public void M(CancellationToken cancellationToken)\n{\n    token = cancellationToken,\n}",
            new RedactionContext { ToolName = "read_file", SourcePath = "D:\\src\\Program.cs", Format = SecretContentFormat.PlainText });

        Assert.Contains("token = cancellationToken,", result.Content);
        Assert.Equal(0, result.RedactionCount);
    }

    [Fact]
    public void Redact_CodeFilePath_StillRedactsPrivateKeyAndUriPassword()
    {
        var result = _redactor.Redact(
            "var key = \"-----BEGIN PRIVATE KEY-----\\nMIIE\\n-----END PRIVATE KEY-----\";\nvar cs = \"postgres://app:sup3rs3cret@db.example/app\";",
            new RedactionContext { ToolName = "read_file", SourcePath = "D:\\src\\Db.cs", Format = SecretContentFormat.PlainText });

        Assert.DoesNotContain("MIIE", result.Content);
        Assert.DoesNotContain("sup3rs3cret", result.Content);
        Assert.Equal(2, result.RedactionCount);
    }

    [Fact]
    public void Redact_CodeFilePath_StillAppliesCustomRules()
    {
        var pipeline = SecretRedactionPipeline.CreateDefault(
            [new CustomRedactRule("vault_token", "hvs\\.[A-Za-z0-9]{16,}", CustomRedactMode.Regex)]);

        var result = pipeline.Redact(
            "var token = \"hvs.abcdef0123456789abcdef\";",
            new RedactionContext { ToolName = "read_file", SourcePath = "D:\\src\\Vault.cs", Format = SecretContentFormat.PlainText });

        Assert.DoesNotContain("hvs.abcdef0123456789", result.Content);
        Assert.Contains("VAULT_TOKEN", result.Content);
    }

    [Fact]
    public void Redact_IdentifierLikeValues_NotRedacted()
    {
        var result = _redactor.Redact(
            "token = ct,\napiKey: \"Cts.Token\"\npwd: options.Password",
            new RedactionContext { ToolName = "bash", Format = SecretContentFormat.PlainText });

        Assert.Contains("token = ct,", result.Content);
        Assert.Contains("Cts.Token", result.Content);
        Assert.Contains("pwd: options.Password", result.Content);
        Assert.Equal(0, result.RedactionCount);
    }

    [Fact]
    public void Redact_DigitShapedValues_StillRedacted()
    {
        var result = _redactor.Redact(
            "apikey = abc123\nsecret: hunter2",
            new RedactionContext { ToolName = "bash", Format = SecretContentFormat.PlainText });

        Assert.DoesNotContain("abc123", result.Content);
        Assert.DoesNotContain("hunter2", result.Content);
        Assert.Equal(2, result.RedactionCount);
    }

    [Fact]
    public void Redact_QuotedJsonProperty_IdentifierValue_NotRedacted()
    {
        var untouched = _redactor.Redact(
            "{ \"apiKey\": \"ct\" }",
            new RedactionContext { ToolName = "bash", Format = SecretContentFormat.PlainText });
        Assert.Equal(0, untouched.RedactionCount);

        var redacted = _redactor.Redact(
            "{ \"apiKey\": \"abc123\" }",
            new RedactionContext { ToolName = "bash", Format = SecretContentFormat.PlainText });
        // Exact count intentionally not asserted: multiple redactors hit the same value and each
        // appends a finding (key-shape rules chain onto the placeholder the JSON redactor wrote).
        Assert.DoesNotContain("abc123", redacted.Content);
    }

    private static string ExtractPlaceholder(string content)
    {
        var match = Regex.Match(content, "\\[REDACTED_[A-Z0-9_]+\\]");
        return match.Success ? match.Value : string.Empty;
    }

}
