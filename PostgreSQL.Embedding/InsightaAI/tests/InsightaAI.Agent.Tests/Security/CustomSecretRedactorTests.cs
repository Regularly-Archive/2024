using InsightaAI.Agent.Security;

namespace InsightaAI.Agent.Tests;

public sealed class CustomSecretRedactorTests
{
    [Fact]
    public void Prefix_Rule_Redacts_Token_Shaped_Values()
    {
        var pipeline = SecretRedactionPipeline.CreateDefault(
            [new CustomRedactRule("sk_key", "sk-", CustomRedactMode.Prefix)]);

        var result = pipeline.Redact(
            "Use key sk-abc123xyz456 for auth.",
            Context());

        Assert.Contains("[REDACTED_SK_KEY_1]", result.Content);
        Assert.DoesNotContain("sk-abc123xyz456", result.Content);
        Assert.Equal(1, result.RedactionCount);
    }

    [Fact]
    public void Regex_Rule_Redacts_Matched_Substrings()
    {
        var pipeline = SecretRedactionPipeline.CreateDefault(
            [new CustomRedactRule(
                "vault_token", "hvs\\.[A-Za-z0-9]{16,}", CustomRedactMode.Regex)]);

        var result = pipeline.Redact(
            "token: hvs.abcdef0123456789abcdef; rotate weekly",
            Context());

        Assert.Contains("[REDACTED_VAULT_TOKEN_1]", result.Content);
        Assert.DoesNotContain("hvs.abcdef0123456789", result.Content);
    }

    [Fact]
    public void Same_Value_Keeps_Same_Placeholder_Across_Calls()
    {
        var pipeline = SecretRedactionPipeline.CreateDefault(
            [new CustomRedactRule("sk_key", "sk-", CustomRedactMode.Prefix)]);

        var first = pipeline.Redact("key: sk-abc123", Context());
        var second = pipeline.Redact("key: sk-abc123", Context());

        Assert.Equal(first.Content, second.Content);
    }

    [Fact]
    public void Leaves_Content_Untouched_When_No_Rule_Matches()
    {
        var pipeline = SecretRedactionPipeline.CreateDefault(
            [new CustomRedactRule("sk_key", "sk-", CustomRedactMode.Prefix)]);

        var result = pipeline.Redact("nothing sensitive here", Context());

        Assert.Equal("nothing sensitive here", result.Content);
        Assert.Equal(0, result.RedactionCount);
    }

    [Fact]
    public void Placeholders_Survive_Later_BuiltIn_Redactors()
    {
        // 链式防护回归：自定义占位符进入后续键值/JSON 规则时不得被再次登记（B 的 GetOrCreate 短路）。
        var pipeline = SecretRedactionPipeline.CreateDefault(
            [new CustomRedactRule("sk_key", "sk-", CustomRedactMode.Prefix)]);

        var result = pipeline.Redact(
            "{ \"apiKey\": \"sk-abc123xyz456\" }",
            new RedactionContext { ToolName = "read_file", Format = SecretContentFormat.Json });

        Assert.Contains("[REDACTED_SK_KEY_1]", result.Content);
        Assert.DoesNotContain("sk-abc123xyz456", result.Content);
        // 唯一一次登记：后续 builtin redactor 对占位符原样放行，不会产生 SK_KEY_2。
        Assert.DoesNotContain("SK_KEY_2", result.Content);
    }

    [Fact]
    public void Prefix_Rule_Requires_Token_Tail_Of_At_Least_Eight()
    {
        var pipeline = SecretRedactionPipeline.CreateDefault(
            [new CustomRedactRule("sk_key", "sk-", CustomRedactMode.Prefix)]);

        var result = pipeline.Redact(
            "bare sk- stays, task-123 too, but sk-prod-key-12345 is a key.",
            Context());

        Assert.Contains("bare sk- stays", result.Content);
        Assert.Contains("task-123 too", result.Content);
        Assert.Contains("[REDACTED_SK_KEY_1]", result.Content);
        Assert.Equal(1, result.RedactionCount);
    }

    [Fact]
    public void Tiny_Regex_Matches_Are_Not_Redacted()
    {
        var pipeline = SecretRedactionPipeline.CreateDefault(
            [new CustomRedactRule("short_id", "\\b[0-9]{2,8}\\b", CustomRedactMode.Regex)]);

        var result = pipeline.Redact("id=42 stays; code=987654 redacts", Context());

        Assert.Contains("id=42", result.Content);
        Assert.Contains("[REDACTED_SHORT_ID_1]", result.Content);
    }

    private static RedactionContext Context() => new()
    {
        ToolName = "bash",
        Format = SecretContentFormat.PlainText
    };
}
