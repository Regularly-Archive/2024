using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Skills;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// skills list --json 的 enabled 字段 join 契约（docs/architecture/skills-cli-contract.md §4.3 / §6.1）：
/// 禁用条目照常输出 + enabled 字段，否则桌面端无法重新启用
/// </summary>
public class SkillsCommandJsonTests : IDisposable
{
    private readonly string _tempDir;

    public SkillsCommandJsonTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"skillsjson_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task BuildSkillScopeJsonAsync_JoinsEnabledFromStateFile()
    {
        // Arrange：两个技能，其一禁用
        var skillsDir = Path.Combine(_tempDir, "skills");
        CreateSkill(skillsDir, "on-skill", """
            ---
            name: on-skill
            description: enabled skill
            ---
            Instructions.
            """);
        CreateSkill(skillsDir, "off-skill", """
            ---
            name: off-skill
            description: disabled skill
            ---
            Instructions.
            """);
        await SkillStateStore.FromDirectory(skillsDir).SetDisabledAsync("off-skill", disabled: true);

        // Act
        var json = await SkillsCommand.BuildSkillScopeJsonAsync("global", skillsDir);

        // Assert：禁用条目照列且 enabled=false
        Assert.Equal(2, json.Skills.Count);
        Assert.True(json.Skills.First(s => s.Name == "on-skill").Enabled);
        Assert.False(json.Skills.First(s => s.Name == "off-skill").Enabled);
    }

    [Fact]
    public async Task BuildSkillScopeJsonAsync_NoStateFile_AllEnabled()
    {
        // Arrange
        var skillsDir = Path.Combine(_tempDir, "skills");
        CreateSkill(skillsDir, "on-skill", """
            ---
            name: on-skill
            description: enabled skill
            ---
            Instructions.
            """);

        // Act
        var json = await SkillsCommand.BuildSkillScopeJsonAsync("global", skillsDir);

        // Assert：缺失 = 全启用
        Assert.True(json.Skills.First(s => s.Name == "on-skill").Enabled);
    }

    [Fact]
    public void ToSkillJsonItem_DefaultEnabled_IncludesPath()
    {
        var skill = new SkillMetadata
        {
            Name = "test-skill",
            Description = "test",
            DirectoryPath = Path.Combine(_tempDir, "skills", "test-skill")
        };

        var item = SkillsCommand.ToSkillJsonItem(skill);

        Assert.True(item.Enabled); // 缺省启用
        Assert.Equal(skill.DirectoryPath, item.Path);
    }

    private static void CreateSkill(string skillsDir, string name, string skillMdContent)
    {
        var skillDir = Path.Combine(skillsDir, name);
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), skillMdContent);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 清理失败不影响测试结果
        }
    }
}
