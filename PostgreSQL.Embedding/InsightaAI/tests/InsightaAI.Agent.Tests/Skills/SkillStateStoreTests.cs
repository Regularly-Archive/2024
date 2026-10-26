using InsightaAI.Agent.Skills;

namespace InsightaAI.Agent.Tests.Skills;

/// <summary>
/// SkillStateStore 测试：skill-state.json 黑名单语义、幂等、损坏容错、路径推导、原子写
/// （schema 见 docs/architecture/skills-cli-contract.md §6.1）
/// </summary>
public class SkillStateStoreTests : IDisposable
{
    private readonly string _tempDir;

    public SkillStateStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"skillstate_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task GetDisabledAsync_MissingFile_ReturnsEmpty()
    {
        var store = new SkillStateStore(Path.Combine(_tempDir, "skill-state.json"));

        var disabled = await store.GetDisabledAsync();

        Assert.Empty(disabled); // 文件缺失 = 全启用
    }

    [Fact]
    public async Task SetDisabledAsync_Disable_ReturnsName()
    {
        var store = new SkillStateStore(Path.Combine(_tempDir, "skill-state.json"));

        await store.SetDisabledAsync("test-skill", disabled: true);

        var disabled = await store.GetDisabledAsync();
        Assert.Contains("test-skill", disabled);
        Assert.True(await store.IsDisabledAsync("test-skill"));
    }

    [Fact]
    public async Task SetDisabledAsync_DisableTwice_IdempotentSingleEntry()
    {
        var store = new SkillStateStore(Path.Combine(_tempDir, "skill-state.json"));

        await store.SetDisabledAsync("test-skill", disabled: true);
        await store.SetDisabledAsync("test-skill", disabled: true);

        var disabled = await store.GetDisabledAsync();
        Assert.Single(disabled);
    }

    [Fact]
    public async Task SetDisabledAsync_Enable_RemovesFromList()
    {
        var store = new SkillStateStore(Path.Combine(_tempDir, "skill-state.json"));
        await store.SetDisabledAsync("test-skill", disabled: true);

        await store.SetDisabledAsync("test-skill", disabled: false);

        var disabled = await store.GetDisabledAsync();
        Assert.Empty(disabled);
        Assert.False(await store.IsDisabledAsync("test-skill"));
    }

    [Fact]
    public async Task SetDisabledAsync_EnableWhenAlreadyEnabled_DoesNotThrow()
    {
        var store = new SkillStateStore(Path.Combine(_tempDir, "skill-state.json"));

        await store.SetDisabledAsync("test-skill", disabled: false); // 幂等：无文件也安全

        Assert.Empty(await store.GetDisabledAsync());
    }

    [Fact]
    public async Task SetDisabledAsync_MultipleNames_Preserved()
    {
        var store = new SkillStateStore(Path.Combine(_tempDir, "skill-state.json"));

        await store.SetDisabledAsync("skill-a", disabled: true);
        await store.SetDisabledAsync("skill-b", disabled: true);
        await store.SetDisabledAsync("skill-a", disabled: false);

        var disabled = await store.GetDisabledAsync();
        Assert.Single(disabled);
        Assert.Contains("skill-b", disabled);
        Assert.DoesNotContain("skill-a", disabled);
    }

    [Fact]
    public async Task GetDisabledAsync_CorruptJson_ReturnsEmptyAndWarns()
    {
        var path = Path.Combine(_tempDir, "skill-state.json");
        await File.WriteAllTextAsync(path, "{ 这不是合法 JSON");
        string? warning = null;

        var store = new SkillStateStore(path, w => warning = w);
        var disabled = await store.GetDisabledAsync();

        Assert.Empty(disabled); // 损坏 = 全启用，不 block 启动
        Assert.NotNull(warning);
    }

    [Fact]
    public async Task GetDisabledAsync_WrongShape_ReturnsEmpty()
    {
        var path = Path.Combine(_tempDir, "skill-state.json");
        await File.WriteAllTextAsync(path, """{"disabledSkills": "not-an-array"}""");

        var store = new SkillStateStore(path);

        Assert.Empty(await store.GetDisabledAsync());
    }

    [Fact]
    public async Task SetDisabledAsync_WritesVersionAndValidJson()
    {
        var path = Path.Combine(_tempDir, "skill-state.json");
        var store = new SkillStateStore(path);

        await store.SetDisabledAsync("test-skill", disabled: true);

        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"version\"", json);
        Assert.Contains("test-skill", json);
        Assert.False(File.Exists(path + ".tmp")); // 原子写：临时文件已替换
    }

    [Fact]
    public void FromDirectory_DerivesSiblingStateFile()
    {
        var skillsDir = Path.Combine(_tempDir, ".agents", "skills");

        var store = SkillStateStore.FromDirectory(skillsDir);

        Assert.Equal(
            Path.Combine(_tempDir, ".agents", "skill-state.json"),
            store.StateFilePath);
    }

    [Fact]
    public async Task FromDirectory_RoundtripAcrossScopes_Independent()
    {
        // 全局 / 项目各自独立：禁用其一不影响另一 scope
        var globalSkillsDir = Path.Combine(_tempDir, "global", ".agents", "skills");
        var projectSkillsDir = Path.Combine(_tempDir, "project", ".agents", "skills");
        Directory.CreateDirectory(globalSkillsDir);
        Directory.CreateDirectory(projectSkillsDir);
        var globalStore = SkillStateStore.FromDirectory(globalSkillsDir);
        var projectStore = SkillStateStore.FromDirectory(projectSkillsDir);

        await globalStore.SetDisabledAsync("test-skill", disabled: true);

        Assert.True(await globalStore.IsDisabledAsync("test-skill"));
        Assert.False(await projectStore.IsDisabledAsync("test-skill"));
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
