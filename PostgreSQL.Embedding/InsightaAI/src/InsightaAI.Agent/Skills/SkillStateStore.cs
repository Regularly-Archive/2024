using System.Text.Json;
using System.Text.Json.Serialization;

namespace InsightaAI.Agent.Skills;

/// <summary>
/// 技能启用/禁用状态存储（skill-state.json，per-scope 双文件：
/// 全局 ~/.agents/skill-state.json + 项目 &lt;cwd&gt;/.agents/skill-state.json，
/// 与同 scope 的 mcp.json 平级，不放 skills/ 目录内）。
///
/// 语义（docs/architecture/skills-cli-contract.md §6.1）：
/// - disabledSkills 黑名单，条目缺席 / 文件缺失 = 启用（默认 true，存量零迁移）；
/// - key 用 frontmatter name；enable = 移除、disable = 追加（幂等），均不触碰 SKILL.md；
/// - 文件损坏视为空列表（全启用）+ 警告回调，不 block 启动；
/// - 写走 temp + File.Move 原子替换（对齐 JsonMcpServerProvider 先例）。
/// </summary>
public sealed class SkillStateStore
{
    private static readonly HashSet<string> EmptySet = new(StringComparer.Ordinal);

    private readonly string _stateFilePath;
    private readonly Action<string>? _logWarning;

    public SkillStateStore(string stateFilePath, Action<string>? logWarning = null)
    {
        _stateFilePath = stateFilePath;
        _logWarning = logWarning;
    }

    /// <summary>
    /// 按技能目录推导状态文件位置：skills 根目录同级的 skill-state.json
    /// （.agents/skills → .agents/skill-state.json）。
    /// </summary>
    public static SkillStateStore FromDirectory(string skillsDirectory, Action<string>? logWarning = null)
    {
        var full = Path.GetFullPath(skillsDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetDirectoryName(full);
        var statePath = string.IsNullOrEmpty(root)
            ? Path.Combine(full, "skill-state.json") // 退化路径（盘符根），落在目录内
            : Path.Combine(root, "skill-state.json");
        return new SkillStateStore(statePath, logWarning);
    }

    /// <summary>状态文件绝对路径</summary>
    public string StateFilePath => _stateFilePath;

    /// <summary>读取禁用名单（无文件 / 损坏均视为空名单 = 全启用）</summary>
    public async Task<IReadOnlySet<string>> GetDisabledAsync(CancellationToken cancellationToken = default)
    {
        var list = await LoadDisabledListAsync(cancellationToken);
        return list.Count == 0 ? EmptySet : new HashSet<string>(list, StringComparer.Ordinal);
    }

    /// <summary>该技能是否被禁用（缺席 = 启用）</summary>
    public async Task<bool> IsDisabledAsync(string skillName, CancellationToken cancellationToken = default)
    {
        var disabled = await LoadDisabledListAsync(cancellationToken);
        return disabled.Contains(skillName);
    }

    /// <summary>
    /// 设置禁用状态（幂等：已达目标状态则不写盘）。disable = 追加名单，enable = 移出名单。
    /// </summary>
    public async Task SetDisabledAsync(string skillName, bool disabled, CancellationToken cancellationToken = default)
    {
        var current = await LoadDisabledListAsync(cancellationToken);
        var changed = disabled ? current.Add(skillName) : current.Remove(skillName);
        if (!changed)
        {
            return;
        }

        var file = new SkillStateFile { DisabledSkills = current.ToList() };
        var dir = Path.GetDirectoryName(_stateFilePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // 原子写：先写临时文件再替换，避免进程中断/并发写损坏 skill-state.json
        var tmpPath = _stateFilePath + ".tmp";
        var json = JsonSerializer.Serialize(file, JsonOptions);
        await File.WriteAllTextAsync(tmpPath, json, cancellationToken);
        File.Move(tmpPath, _stateFilePath, overwrite: true);
    }

    private async Task<HashSet<string>> LoadDisabledListAsync(CancellationToken cancellationToken)
    {
        string json;
        try
        {
            json = await File.ReadAllTextAsync(_stateFilePath, cancellationToken);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new HashSet<string>(StringComparer.Ordinal); // 缺失 = 全启用
        }

        try
        {
            var file = JsonSerializer.Deserialize<SkillStateFile>(json, JsonOptions);
            var list = file?.DisabledSkills;
            return list == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(list.Where(n => !string.IsNullOrWhiteSpace(n)), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // 损坏容错：视为空列表（全启用）+ 警告，不 block 启动
            _logWarning?.Invoke($"skill-state.json 解析失败，按全启用处理（{_stateFilePath}）：{ex.Message}");
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private sealed class SkillStateFile
    {
        [JsonPropertyName("version")]
        public int Version { get; init; } = 1;

        [JsonPropertyName("disabledSkills")]
        public List<string>? DisabledSkills { get; init; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
