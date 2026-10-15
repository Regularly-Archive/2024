using System.Text.Json;
using InsightaAI.Agent.Cli.Commands;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// project list --json 投影契约：camelCase 字段名由本测试锁定（对齐 ConfigApplicationTests 的做法）。
/// </summary>
public class ProjectJsonProjectionTests
{
    [Fact]
    public void ProjectsJsonDocument_ShouldUseCamelCaseFields()
    {
        var doc = new ProjectsJsonDocument(
            Version: 1,
            Projects:
            [
                new ProjectJsonItem(
                    Id: "a67c12ea622f",
                    Path: @"D:\Projects\demo",
                    Name: "demo",
                    CreatedAt: new DateTime(2026, 10, 9, 8, 0, 0, DateTimeKind.Utc),
                    UpdatedAt: new DateTime(2026, 10, 9, 9, 0, 0, DateTimeKind.Utc)),
            ]);

        var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });

        Assert.Contains("\"version\":1", json);
        Assert.Contains("\"projects\":[", json);
        Assert.Contains("\"id\":\"a67c12ea622f\"", json);
        Assert.Contains("\"path\":", json);
        Assert.Contains("\"name\":\"demo\"", json);
        Assert.Contains("\"createdAt\":", json);
        Assert.Contains("\"updatedAt\":", json);
    }

    [Fact]
    public void ProjectsJsonDocument_ShouldOmitNullName()
    {
        var doc = new ProjectsJsonDocument(
            Version: 1,
            Projects:
            [
                new ProjectJsonItem("a67c12ea622f", @"D:\Projects\demo", null,
                    DateTime.UtcNow, DateTime.UtcNow),
            ]);

        var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });

        Assert.DoesNotContain("\"name\"", json);
    }
}
