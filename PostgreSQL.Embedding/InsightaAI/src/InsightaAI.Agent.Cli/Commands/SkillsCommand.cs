using System.CommandLine;
using System.Text.Encodings.Web;
using System.Text.Json;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Skills.Local;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>
/// skills 命令 - 管理 Agent Skills
/// </summary>
public class SkillsCommand
{
    /// <summary>
    /// 创建命令对象
    /// </summary>
    public Command Create()
    {
        var command = new Command("skills", CliStrings.SkillsDescription);

        // list 子命令
        var listCommand = new Command("list", CliStrings.SkillsListDescription);
        var scopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescription);
        var listJsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        listCommand.AddOption(scopeOption);
        listCommand.AddOption(listJsonOption);
        listCommand.SetHandler((scope, json) => ListSkillsAsync(scope, json), scopeOption, listJsonOption);

        // install 子命令
        var installCommand = new Command("install", CliStrings.SkillsInstallDescription);
        var pathArgument = new Argument<string>("path", CliStrings.SkillsPathArgumentDescription);
        var installScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescriptionWithDefault);
        installCommand.AddArgument(pathArgument);
        installCommand.AddOption(installScopeOption);
        installCommand.SetHandler((path, scope) => InstallSkillAsync(path, scope), pathArgument, installScopeOption);

        // uninstall 子命令
        var uninstallCommand = new Command("uninstall", CliStrings.SkillsUninstallDescription);
        var nameArgument = new Argument<string>("name", CliStrings.SkillsNameArgumentDescription);
        var uninstallScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescription);
        uninstallCommand.AddArgument(nameArgument);
        uninstallCommand.AddOption(uninstallScopeOption);
        uninstallCommand.SetHandler((name, scope) => UninstallSkillAsync(name, scope), nameArgument, uninstallScopeOption);

        // enable / disable 子命令（S2：skill-state.json 启用/禁用状态）
        var enableCommand = new Command("enable", CliStrings.SkillsEnableDescription);
        var enableNameArgument = new Argument<string>("name", CliStrings.SkillsNameArgumentDescription);
        var enableScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescriptionWithDefault);
        enableCommand.AddArgument(enableNameArgument);
        enableCommand.AddOption(enableScopeOption);
        enableCommand.SetHandler((name, scope) => SetSkillEnabledAsync(name, scope, enabled: true), enableNameArgument, enableScopeOption);

        var disableCommand = new Command("disable", CliStrings.SkillsDisableDescription);
        var disableNameArgument = new Argument<string>("name", CliStrings.SkillsNameArgumentDescription);
        var disableScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescriptionWithDefault);
        disableCommand.AddArgument(disableNameArgument);
        disableCommand.AddOption(disableScopeOption);
        disableCommand.SetHandler((name, scope) => SetSkillEnabledAsync(name, scope, enabled: false), disableNameArgument, disableScopeOption);

        command.AddCommand(listCommand);
        command.AddCommand(installCommand);
        command.AddCommand(uninstallCommand);
        command.AddCommand(enableCommand);
        command.AddCommand(disableCommand);

        return command;
    }

    /// <summary>
    /// 列出所有可用的 Skills
    /// </summary>
    private async Task ListSkillsAsync(string? scope, bool json = false)
    {
        var showGlobal = scope == null || scope == "global";
        var showProject = scope == null || scope == "project";

        if (json)
        {
            await ListSkillsJsonAsync(showGlobal, showProject);
            return;
        }

        if (showGlobal)
        {
            await ListSkillsInDirectory(CliConfig.GlobalSkillsDir, "Global");
        }

        if (showProject)
        {
            if (showGlobal) AnsiConsole.WriteLine();
            await ListSkillsInDirectory(CliConfig.ProjectSkillsDir, "Project");
        }
    }

    /// <summary>
    /// 列出指定目录下的 Skills
    /// </summary>
    private async Task ListSkillsInDirectory(string skillsDir, string scopeName)
    {
        var directory = Markup.Escape(skillsDir);
        AnsiConsole.MarkupLine($"[bold blue]{GetScopeDisplayName(scopeName)}[/] [dim]({directory})[/]");

        if (!Directory.Exists(skillsDir))
        {
            AnsiConsole.MarkupLine($"[dim]  {CliStrings.SkillsListEmpty}[/]");
            return;
        }

        // 全量列出（禁用条目照列并标注，与 skills list --json 的 enabled 字段契约一致）
        var provider = new LocalSkillProvider(skillsDir, applySkillStateFilter: false);
        var disabled = await SkillStateStore.FromDirectory(skillsDir).GetDisabledAsync();
        var skills = new List<SkillMetadata>();

        await foreach (var skill in provider.ListSkillsAsync())
        {
            skills.Add(skill);
        }

        if (skills.Count == 0)
        {
            AnsiConsole.MarkupLine($"[dim]  {CliStrings.SkillsListEmpty}[/]");
            return;
        }

        var table = new Table()
            .AddColumn(CliStrings.SkillsListFieldName)
            .AddColumn(CliStrings.SkillsListFieldEnabled)
            .AddColumn(CliStrings.SkillsListFieldDescription)
            .Border(TableBorder.Rounded);

        foreach (var skill in skills)
        {
            var stateText = disabled.Contains(skill.Name)
                ? $"[yellow]{CliStrings.SkillStateDisabled}[/]"
                : $"[green]{CliStrings.SkillStateEnabled}[/]";
            table.AddRow(
                new Markup(Markup.Escape(skill.Name)),
                new Markup(stateText),
                new Text(skill.Description ?? string.Empty));
        }

        AnsiConsole.Write(table);
    }

    /// <summary>
    /// 安装 Skill。返回进程退出码：0 成功，1 失败（保持 "exit code + stderr" 契约）。
    /// </summary>
    private async Task<int> InstallSkillAsync(string sourcePath, string? scope)
    {
        var targetDir = scope == "project" ? CliConfig.ProjectSkillsDir : CliConfig.GlobalSkillsDir;

        // 验证源路径
        if (!Directory.Exists(sourcePath))
        {
            var message = CliStrings.Format(
                "SkillSourceDirectoryNotFoundFormat",
                Markup.Escape(sourcePath));
            AnsiConsole.MarkupLine($"[red]{CliStrings.ErrorPrefix}: {message}[/]");
            return 1;
        }

        var skillMdPath = Path.Combine(sourcePath, "SKILL.md");
        if (!File.Exists(skillMdPath))
        {
            AnsiConsole.MarkupLine($"[red]{CliStrings.ErrorPrefix}: {CliStrings.SkillManifestMissing}[/]");
            return 1;
        }

        // 解析 SKILL.md 获取 skill 名称
        var content = await File.ReadAllTextAsync(skillMdPath);
        var metadata = LocalSkillProvider.ParseMetadata(content);

        if (metadata == null)
        {
            AnsiConsole.MarkupLine($"[red]{CliStrings.ErrorPrefix}: {CliStrings.SkillManifestInvalid}[/]");
            return 1;
        }

        // 确保目标目录存在
        if (!Directory.Exists(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        var skillTargetDir = Path.Combine(targetDir, metadata.Name);

        // 检查是否已存在
        if (Directory.Exists(skillTargetDir))
        {
            var overwrite = AnsiConsole.Confirm(
                CliStrings.Format("SkillOverwritePromptFormat", Markup.Escape(metadata.Name)));
            if (!overwrite)
            {
                AnsiConsole.MarkupLine($"[yellow]{CliStrings.CommonCancelled}[/]");
                return 1;
            }
            Directory.Delete(skillTargetDir, true);
        }

        // 复制目录
        CopyDirectory(sourcePath, skillTargetDir);

        var installed = CliStrings.Format(
            "SkillInstalledFormat",
            Markup.Escape(metadata.Name),
            Markup.Escape(skillTargetDir));
        AnsiConsole.MarkupLine($"[green]✓[/] {installed}");
        return 0;
    }

    /// <summary>
    /// 卸载 Skill。返回进程退出码：0 成功，1 未找到。
    /// </summary>
    private async Task<int> UninstallSkillAsync(string skillName, string? scope)
    {
        var showGlobal = scope == null || scope == "global";
        var showProject = scope == null || scope == "project";
        var removed = false;

        if (showGlobal)
        {
            removed |= await RemoveSkillFromDirectory(CliConfig.GlobalSkillsDir, skillName, "Global");
        }

        if (showProject)
        {
            removed |= await RemoveSkillFromDirectory(CliConfig.ProjectSkillsDir, skillName, "Project");
        }

        if (!removed)
        {
            var message = CliStrings.Format("SkillNotFoundFormat", Markup.Escape(skillName));
            AnsiConsole.MarkupLine($"[yellow]{message}[/]");
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// 从指定目录删除 Skill
    /// </summary>
    private async Task<bool> RemoveSkillFromDirectory(string skillsDir, string skillName, string scopeName)
    {
        if (!Directory.Exists(skillsDir))
        {
            return false;
        }

        var skillDir = Path.Combine(skillsDir, skillName);
        if (!Directory.Exists(skillDir))
        {
            return false;
        }

        // 验证是否是有效的 Skill 目录
        var skillMdPath = Path.Combine(skillDir, "SKILL.md");
        if (!File.Exists(skillMdPath))
        {
            return false;
        }

        Directory.Delete(skillDir, true);
        var message = CliStrings.Format(
            "SkillRemovedFormat",
            GetScopeDisplayName(scopeName),
            Markup.Escape(skillName));
        AnsiConsole.MarkupLine($"[green]✓[/] {message}");
        return true;
    }

    private static string GetScopeDisplayName(string scope)
    {
        return scope.Equals("project", StringComparison.OrdinalIgnoreCase)
            ? CliStrings.ScopeProject
            : CliStrings.ScopeGlobal;
    }

    /// <summary>
    /// 递归复制目录
    /// </summary>
    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);

        // 复制文件
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var fileName = Path.GetFileName(file);
            var targetFile = Path.Combine(targetDir, fileName);
            File.Copy(file, targetFile, true);
        }

        // 递归复制子目录
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            var dirName = Path.GetFileName(dir);
            var targetSubDir = Path.Combine(targetDir, dirName);
            CopyDirectory(dir, targetSubDir);
        }
    }

    /// <summary>
    /// 启用/禁用 Skill（写 skill-state.json，幂等）。返回进程退出码：0 成功，1 失败。
    /// scope 缺省 global（对齐 mcp add 先例）；同名双 scope 时须显式指定
    /// （§6.1 已知行为：禁用单副本 = 回落另一 scope 副本，技能可能仍生效）。
    /// </summary>
    private static async Task<int> SetSkillEnabledAsync(string skillName, string? scope, bool enabled)
    {
        string skillsDir;
        if (scope is null or "global")
        {
            skillsDir = CliConfig.GlobalSkillsDir;
        }
        else if (scope == "project")
        {
            skillsDir = CliConfig.ProjectSkillsDir;
        }
        else
        {
            AnsiConsole.MarkupLine($"[red]{CliStrings.ErrorPrefix}[/] {Markup.Escape(CliStrings.Format("SkillScopeInvalidFormat", scope))}");
            return 1;
        }

        // 存在性校验：对齐 mcp update 的 not-found 语义（报错退出非 0）
        if (!await SkillExistsAsync(skillsDir, skillName))
        {
            AnsiConsole.MarkupLine($"[red]{CliStrings.ErrorPrefix}[/] {Markup.Escape(CliStrings.Format("SkillNotFoundFormat", skillName))}");
            return 1;
        }

        await SkillStateStore.FromDirectory(skillsDir).SetDisabledAsync(skillName, !enabled);

        var scopeDisplay = GetScopeDisplayName(scope == "project" ? "project" : "global");
        var message = enabled
            ? CliStrings.Format("SkillEnabledFormat", scopeDisplay, Markup.Escape(skillName))
            : CliStrings.Format("SkillDisabledFormat", scopeDisplay, Markup.Escape(skillName));
        AnsiConsole.MarkupLine($"[green]✓[/] {message}");
        return 0;
    }

    /// <summary>
    /// 检查 Skill 是否存在于指定 scope（key = frontmatter name；全量扫描，不受启用状态影响）
    /// </summary>
    private static async Task<bool> SkillExistsAsync(string skillsDir, string skillName)
    {
        if (!Directory.Exists(skillsDir))
        {
            return false;
        }

        var provider = new LocalSkillProvider(skillsDir, applySkillStateFilter: false);
        await foreach (var skill in provider.ListSkillsAsync())
        {
            if (skill.Name == skillName)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 以 JSON 输出 list 结果（scope sections 数组，供机器消费）
    /// </summary>
    private static async Task ListSkillsJsonAsync(bool showGlobal, bool showProject)
    {
        var sections = new List<SkillScopeJson>();

        if (showGlobal) sections.Add(await BuildSkillScopeJsonAsync("global", CliConfig.GlobalSkillsDir));
        if (showProject) sections.Add(await BuildSkillScopeJsonAsync("project", CliConfig.ProjectSkillsDir));

        Console.Out.WriteLine(
            JsonSerializer.Serialize(sections, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
    }

    /// <summary>
    /// 收集单个 scope 目录下的 Skill 投影；目录不存在时返回空列表
    /// </summary>
    public static async Task<SkillScopeJson> BuildSkillScopeJsonAsync(string scope, string skillsDir)
    {
        var skills = new List<SkillJsonItem>();

        if (Directory.Exists(skillsDir))
        {
            // 全量输出（禁用条目照列）+ join 同 scope skill-state.json 的 enabled 字段（§6.1 契约）
            var disabled = await SkillStateStore.FromDirectory(skillsDir).GetDisabledAsync();
            var provider = new LocalSkillProvider(skillsDir, applySkillStateFilter: false);
            await foreach (var skill in provider.ListSkillsAsync())
            {
                skills.Add(ToSkillJsonItem(skill, enabled: !disabled.Contains(skill.Name)));
            }
        }

        return new SkillScopeJson(scope, skillsDir, skills);
    }

    /// <summary>
    /// SkillMetadata 到 JSON 投影的映射
    /// </summary>
    public static SkillJsonItem ToSkillJsonItem(SkillMetadata skill, bool enabled = true) => new(
        skill.Name,
        skill.Description,
        skill.AllowedTools,
        skill.DirectoryPath ?? string.Empty,
        enabled);
}

/// <summary>
/// skills list --json 的单个 scope section
/// </summary>
public sealed record SkillScopeJson(string Scope, string Path, IReadOnlyList<SkillJsonItem> Skills);

/// <summary>
/// skills list --json 的单条输出契约
/// </summary>
public sealed record SkillJsonItem(string Name, string Description, string[]? AllowedTools, string Path, bool Enabled = true);
