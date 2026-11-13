using InsightaAI.Agent.Cli.Models;
using Xunit;

namespace InsightaAI.Agent.Cli.Tests;

public sealed class PermissionPolicyParserTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TryParse_Unspecified_ReturnsNullPolicy(string? value)
    {
        Assert.True(PermissionPolicyParser.TryParse(value, out var policy));
        Assert.Null(policy);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("Default")]
    public void TryParse_Default_ReturnsDefault(string? value)
    {
        Assert.True(PermissionPolicyParser.TryParse(value, out var policy));
        Assert.Equal(PermissionPolicy.Default, policy);
    }

    [Theory]
    [InlineData("full-access")]
    [InlineData("full_access")]
    [InlineData("fullaccess")]
    [InlineData("Full-Access")]
    public void TryParse_FullAccessVariants_ReturnFullAccess(string? value)
    {
        Assert.True(PermissionPolicyParser.TryParse(value, out var policy));
        Assert.Equal(PermissionPolicy.FullAccess, policy);
    }

    [Theory]
    [InlineData("yolo")]
    [InlineData("none")]
    [InlineData("off")]
    public void TryParse_UnknownValue_Fails(string? value)
    {
        Assert.False(PermissionPolicyParser.TryParse(value, out var policy));
        Assert.Null(policy);
    }

    [Fact]
    public void PermissionPolicy_JsonStringNames_AreSnakeCase()
    {
        // desktop IPC / 未来持久化槽位的 JSON 契约：default / full_access（snake_case）。
        // 策略本身刻意不入 config.json（会话/任务级显式决策），此契约仅供 IPC 帧。
        // JsonStringEnumMemberName 仅在 JsonStringEnumConverter 下被读取（裸枚举序列化为数字）。
        var options = new System.Text.Json.JsonSerializerOptions
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        Assert.Equal("default", System.Text.Json.JsonSerializer.Serialize(PermissionPolicy.Default, options).Trim('"'));
        Assert.Equal("full_access", System.Text.Json.JsonSerializer.Serialize(PermissionPolicy.FullAccess, options).Trim('"'));
    }
}
