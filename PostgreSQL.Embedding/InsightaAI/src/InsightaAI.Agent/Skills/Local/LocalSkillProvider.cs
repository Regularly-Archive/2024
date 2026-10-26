using System.Runtime.CompilerServices;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace InsightaAI.Agent.Skills.Local;

/// <summary>
/// 本地文件系统 Skill 提供者
/// 扫描指定目录下的 SKILL.md 文件
/// </summary>
public class LocalSkillProvider : ISkillProvider
{
    private static readonly IDeserializer FrontmatterDeserializer = new DeserializerBuilder()
        .WithNamingConvention(HyphenatedNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private readonly string _skillsDirectory;
    private readonly SkillStateStore? _stateStore;

    public string ProviderName => "local";

    /// <summary>
    /// 创建本地 Skill 提供者
    /// </summary>
    /// <param name="skillsDirectory">Skills 目录路径，如 ~/.agents/skills</param>
    /// <param name="applySkillStateFilter">
    /// 是否应用 skill-state.json 启用/禁用过滤（默认开启，内核语义）：
    /// 禁用技能不出现在 ListSkillsAsync、LoadSkillAsync 直接拒绝。
    /// CLI skills list 需全量输出（含禁用条目 + enabled 字段）时置 false 并自行 join 状态。
    /// </param>
    public LocalSkillProvider(string skillsDirectory, bool applySkillStateFilter = true)
    {
        _skillsDirectory = skillsDirectory;
        _stateStore = applySkillStateFilter ? SkillStateStore.FromDirectory(skillsDirectory) : null;
    }

    /// <summary>
    /// 使用默认路径创建（~/.insighta/.skills）
    /// </summary>
    public LocalSkillProvider() : this(GetDefaultSkillsDirectory()) { }

    public async IAsyncEnumerable<SkillMetadata> ListSkillsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_skillsDirectory))
        {
            yield break;
        }

        // skill-state.json 过滤：禁用技能不进列表（CLI skills list 用 applySkillStateFilter:false 自行 join 全量）
        var disabled = _stateStore is null ? null : await _stateStore.GetDisabledAsync(cancellationToken);

        foreach (var skillDir in Directory.GetDirectories(_skillsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var skillMdPath = Path.Combine(skillDir, "SKILL.md");
            if (!File.Exists(skillMdPath))
            {
                continue;
            }

            SkillMetadata? metadata = null;
            try
            {
                metadata = await ParseMetadataAsync(skillMdPath, cancellationToken);
            }
            catch
            {
                // 跳过解析失败的 skill
                continue;
            }

            if (metadata != null)
            {
                if (disabled?.Contains(metadata.Name) == true)
                {
                    continue; // 已禁用（key = frontmatter name）
                }

                // 附带真实目录路径：frontmatter name 可能与目录名不一致，不能由 name 反推
                yield return metadata with { DirectoryPath = skillDir };
            }
        }
    }

    public async Task<ISkill?> LoadSkillAsync(string skillName, CancellationToken cancellationToken = default)
    {
        // skill-state.json 过滤：已禁用的 skill 直接拒绝（激活返回空）
        if (_stateStore is not null && await _stateStore.IsDisabledAsync(skillName, cancellationToken))
        {
            return null;
        }

        var skillDir = Path.Combine(_skillsDirectory, skillName);
        var skillMdPath = Path.Combine(skillDir, "SKILL.md");

        if (!File.Exists(skillMdPath))
        {
            return null;
        }

        var content = await File.ReadAllTextAsync(skillMdPath, cancellationToken);
        var (metadata, instructions) = ParseSkillMd(content);

        // 验证 name 与目录名一致
        if (metadata.Name != skillName)
        {
            return null;
        }

        return new LocalSkill(metadata, instructions, skillDir);
    }

    /// <summary>
    /// 从内容解析元数据（静态方法，供 CLI 使用）
    /// </summary>
    public static SkillMetadata? ParseMetadata(string content, string? expectedDirName = null)
    {
        try
        {
            var (metadata, _) = ParseSkillMd(content);

            // 如果指定了目录名，验证一致性
            if (expectedDirName != null)
            {
                var dirName = Path.GetFileName(expectedDirName);
                if (metadata.Name != dirName)
                {
                    return null;
                }
            }

            return metadata;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 只解析元数据（不读取完整内容）
    /// </summary>
    private async Task<SkillMetadata?> ParseMetadataAsync(string skillMdPath, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(skillMdPath, cancellationToken);
        var (metadata, _) = ParseSkillMd(content);

        return metadata;
    }

    /// <summary>
    /// 解析 SKILL.md 文件，提取 frontmatter 和 body
    /// </summary>
    private static (SkillMetadata Metadata, string Instructions) ParseSkillMd(string content)
    {
        var lines = content.Split('\n');

        // 提取 YAML frontmatter
        var yamlLines = new List<string>();
        var bodyStartIndex = 0;
        bool inFrontmatter = false;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');

            if (i == 0 && line.Trim() == "---")
            {
                inFrontmatter = true;
                continue;
            }

            if (inFrontmatter && line.Trim() == "---")
            {
                bodyStartIndex = i + 1;
                break;
            }

            if (inFrontmatter)
            {
                yamlLines.Add(line);
            }
        }

        // 解析 YAML
        var yamlContent = string.Join("\n", yamlLines);
        var metadata = ParseYamlMetadata(yamlContent);

        // 提取 body
        var bodyLines = lines.Skip(bodyStartIndex);
        var instructions = string.Join("\n", bodyLines).Trim();

        return (metadata, instructions);
    }

    /// <summary>
    /// 使用标准 YAML 解析器解析 frontmatter
    /// </summary>
    private static SkillMetadata ParseYamlMetadata(string yaml)
    {
        var frontmatter = FrontmatterDeserializer.Deserialize<SkillFrontmatter>(yaml)
            ?? throw new InvalidOperationException("SKILL.md frontmatter is empty");

        if (string.IsNullOrWhiteSpace(frontmatter.Name))
        {
            throw new InvalidOperationException("SKILL.md frontmatter must contain 'name' field");
        }

        if (string.IsNullOrWhiteSpace(frontmatter.Description))
        {
            throw new InvalidOperationException("SKILL.md frontmatter must contain 'description' field");
        }

        return new SkillMetadata
        {
            Name = frontmatter.Name,
            Description = frontmatter.Description,
            AllowedTools = FormatAllowedTools(frontmatter.AllowedTools)
        };
    }

    /// <summary>
    /// 将 frontmatter 的 allowed-tools 归一化为工具名数组：
    /// 标量按空白与逗号拆分（agentskills.io 规范为空格分隔，Claude Code 生态存在逗号分隔写法，两者兼容；
    /// Bash(git:*) 等参数语法不含分隔符，不受影响）、YAML 列表逐项递归拆分、null 保持 null。
    /// </summary>
    private static string[]? FormatAllowedTools(object? allowedTools)
    {
        return allowedTools switch
        {
            null => null,
            string value => SplitScalarTools(value),
            IEnumerable<object> values => values
                .SelectMany(v => SplitScalarTools(v?.ToString() ?? string.Empty))
                .ToArray(),
            _ => SplitScalarTools(allowedTools.ToString() ?? string.Empty)
        };
    }

    private static string[] SplitScalarTools(string value) =>
        value.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string GetDefaultSkillsDirectory()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, ".agents", "skills");
    }

    private sealed class SkillFrontmatter
    {
        public string? Name { get; init; }

        public string? Description { get; init; }

        public object? AllowedTools { get; init; }
    }
}
