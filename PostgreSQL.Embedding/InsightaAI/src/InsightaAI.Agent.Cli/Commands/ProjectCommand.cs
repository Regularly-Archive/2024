using System.CommandLine;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Storage.Projects;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>
/// project 命令域——项目注册表（~/.insighta/projects.json）管理。
/// 变更类子命令以 exit code + stderr 为信号；--json 仅供 list 投影。
/// </summary>
public class ProjectCommand
{
    private static readonly InsightaAI.Agent.Storage.Projects.IProjectStore Store =
        new InsightaAI.Agent.Storage.Projects.SqliteProjectStore(
            System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".insighta", "insighta.db"));

    private static IProjectStore CreateStore() => Store;
    public Command Create()
    {
        var command = new Command("project", CliStrings.ProjectDescription);

        var list = new Command("list", CliStrings.ProjectListDescription);
        var listJson = new Option<bool>("--json", CliStrings.ProjectJsonOptionDescription);
        list.AddOption(listJson);
        list.SetHandler(async ctx =>
        {
            var json = ctx.ParseResult.GetValueForOption(listJson);
            ctx.ExitCode = await HandleListAsync(json);
        });
        command.AddCommand(list);

        var add = new Command("add", CliStrings.ProjectAddDescription);
        var addPath = new Argument<string>("path", CliStrings.ProjectPathArgumentDescription);
        var addName = new Option<string?>("--name", CliStrings.ProjectNameOptionDescription);
        add.AddArgument(addPath);
        add.AddOption(addName);
        add.SetHandler(async ctx =>
        {
            var path = ctx.ParseResult.GetValueForArgument(addPath);
            var name = ctx.ParseResult.GetValueForOption(addName);
            ctx.ExitCode = await HandleAddAsync(path, name);
        });
        command.AddCommand(add);

        var open = new Command("open", CliStrings.ProjectOpenDescription);
        var openPath = new Argument<string>("path", CliStrings.ProjectPathArgumentDescription);
        open.AddArgument(openPath);
        open.SetHandler(async ctx =>
        {
            var path = ctx.ParseResult.GetValueForArgument(openPath);
            ctx.ExitCode = await HandleOpenAsync(path);
        });
        command.AddCommand(open);

        var rename = new Command("rename", CliStrings.ProjectRenameDescription);
        var renameTarget = new Argument<string>("target", CliStrings.ProjectTargetArgumentDescription);
        var renameName = new Option<string?>("--name", CliStrings.ProjectNameOptionDescription);
        rename.AddArgument(renameTarget);
        rename.AddOption(renameName);
        rename.SetHandler(async ctx =>
        {
            var target = ctx.ParseResult.GetValueForArgument(renameTarget);
            var name = ctx.ParseResult.GetValueForOption(renameName);
            ctx.ExitCode = await HandleRenameAsync(target, name);
        });
        command.AddCommand(rename);

        var move = new Command("move", CliStrings.ProjectMoveDescription);
        var moveTarget = new Argument<string>("target", CliStrings.ProjectTargetArgumentDescription);
        var movePath = new Argument<string>("path", CliStrings.ProjectNewPathArgumentDescription);
        move.AddArgument(moveTarget);
        move.AddArgument(movePath);
        move.SetHandler(async ctx =>
        {
            var target = ctx.ParseResult.GetValueForArgument(moveTarget);
            var path = ctx.ParseResult.GetValueForArgument(movePath);
            ctx.ExitCode = await HandleMoveAsync(target, path);
        });
        command.AddCommand(move);

        var remove = new Command("remove", CliStrings.ProjectRemoveDescription);
        var removeTarget = new Argument<string>("target", CliStrings.ProjectTargetArgumentDescription);
        remove.AddArgument(removeTarget);
        remove.SetHandler(async ctx =>
        {
            var target = ctx.ParseResult.GetValueForArgument(removeTarget);
            ctx.ExitCode = await HandleRemoveAsync(target);
        });
        command.AddCommand(remove);

        return command;
    }

    private static async Task<int> HandleListAsync(bool json)
    {
        var store = CreateStore();
        var projects = await store.ListAsync().ConfigureAwait(false);
        if (json)
        {
            var doc = new ProjectsJsonDocument(
                Version: 1,
                Projects: projects
                    .Select(p => new ProjectJsonItem(p.Id, p.Path, p.Name, p.CreatedAt, p.UpdatedAt))
                    .ToList());
            Console.WriteLine(JsonSerializer.Serialize(doc, JsonOutputOptions));
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("Id");
        table.AddColumn("Name");
        table.AddColumn("Path");
        table.AddColumn("Updated");
        foreach (var project in projects)
        {
            table.AddRow(
                project.Id,
                Markup.Escape(project.Name ?? string.Empty),
                Markup.Escape(project.Path),
                project.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
        }

        AnsiConsole.Write(table);
        return 0;
    }

    private static async Task<int> HandleAddAsync(string path, string? name)
    {
        var store = CreateStore();
        if (!Directory.Exists(path))
        {
            return Fail(CliStrings.Format("ProjectPathNotFoundFormat", path));
        }

        if (await store.ResolveAsync(path).ConfigureAwait(false) != null)
        {
            return Fail(CliStrings.Format("ProjectAddAlreadyExistsFormat", path));
        }

        var created = await store.UpsertAsync(path).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(name))
        {
            created = await store.RenameAsync(created.Id, name).ConfigureAwait(false) ?? created;
        }

        Ok(CliStrings.Format("ProjectAddDoneFormat", created.Id, created.Path));
        return 0;
    }

    private static async Task<int> HandleOpenAsync(string path)
    {
        var store = CreateStore();
        if (!Directory.Exists(path))
        {
            return Fail(CliStrings.Format("ProjectPathNotFoundFormat", path));
        }

        var record = await store.UpsertAsync(path).ConfigureAwait(false);
        Ok(CliStrings.Format("ProjectOpenDoneFormat", record.Id, record.Path));
        return 0;
    }

    private static async Task<int> HandleRenameAsync(string target, string? name)
    {
        var store = CreateStore();
        var record = await store.ResolveAsync(target).ConfigureAwait(false);
        if (record == null)
        {
            return Fail(CliStrings.Format("ProjectNotFoundFormat", target));
        }

        var updated = await store.RenameAsync(record.Id, name).ConfigureAwait(false);
        Ok(CliStrings.Format("ProjectRenameDoneFormat", record.Id, updated?.Name ?? "-"));
        return 0;
    }

    private static async Task<int> HandleMoveAsync(string target, string newPath)
    {
        var store = CreateStore();
        var record = await store.ResolveAsync(target).ConfigureAwait(false);
        if (record == null)
        {
            return Fail(CliStrings.Format("ProjectNotFoundFormat", target));
        }

        if (!Directory.Exists(newPath))
        {
            return Fail(CliStrings.Format("ProjectPathNotFoundFormat", newPath));
        }

        try
        {
            var moved = await store.MoveAsync(record.Id, newPath).ConfigureAwait(false);
            Ok(CliStrings.Format("ProjectMoveDoneFormat", record.Id, moved?.Path ?? newPath));
            return 0;
        }
        catch (InvalidOperationException ex)
        {
            return Fail(ex.Message);
        }
    }

    private static async Task<int> HandleRemoveAsync(string target)
    {
        var store = CreateStore();
        var record = await store.ResolveAsync(target).ConfigureAwait(false);
        if (record == null)
        {
            return Fail(CliStrings.Format("ProjectNotFoundFormat", target));
        }

        await store.RemoveAsync(record.Id).ConfigureAwait(false);
        Ok(CliStrings.Format("ProjectRemoveDoneFormat", record.Id));
        return 0;
    }

    private static void Ok(string message) =>
        AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(message)}");

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    private static readonly JsonSerializerOptions JsonOutputOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>project list --json 投影契约（camelCase 字段名由测试锁定）。</summary>
public sealed record ProjectJsonItem(string Id, string Path, string? Name, DateTime CreatedAt, DateTime UpdatedAt);

/// <summary>projects.json 文档的 list 投影。</summary>
public sealed record ProjectsJsonDocument(int Version, IReadOnlyList<ProjectJsonItem> Projects);
