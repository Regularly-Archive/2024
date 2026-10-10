using System.CommandLine;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.UI;
using InsightaAI.Agent.Storage;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>
/// sessions 命令 - 查看历史会话
/// </summary>
public class SessionsCommand
{
    private const int PageSize = 10;
    private readonly IMessageStorage _storage;
    private readonly ChatRenderer _renderer = new();

    public SessionsCommand(IMessageStorage storage)
    {
        _storage = storage;
    }

    /// <summary>
    /// 创建命令对象
    /// </summary>
    public Command Create()
    {
        return CreateCommand(ListAsync, DeleteAsync);
    }

    /// <summary>
    /// 创建由 DI Scope 执行的命令对象。
    /// </summary>
    public static Command Create(IServiceScopeFactory scopeFactory)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);

        return CreateCommand(
            (filter, json) => ExecuteListInScopeAsync(scopeFactory, filter, json),
            sessionId => ExecuteDeleteInScopeAsync(scopeFactory, sessionId));
    }

    private static Command CreateCommand(
        Func<string?, bool, Task<int>> list,
        Func<string?, Task> delete)
    {
        var command = new Command("sessions", CliStrings.SessionsDescription);
        var listCommand = new Command("list", CliStrings.SessionsListDescription);
        var projectOption = new Option<string?>("--project", CliStrings.SessionsListProjectOption);
        var jsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        listCommand.AddOption(projectOption);
        listCommand.AddOption(jsonOption);
        listCommand.SetHandler(async ctx =>
        {
            var project = ctx.ParseResult.GetValueForOption(projectOption);
            var json = ctx.ParseResult.GetValueForOption(jsonOption);
            ctx.ExitCode = await list(project, json);
        });

        var deleteCommand = new Command("delete", CliStrings.SessionsDeleteDescription);
        var sessionIdOption = new Option<string?>("--sessionId", CliStrings.SessionsDeleteSessionIdOption)
        {
            IsRequired = true
        };
        deleteCommand.AddOption(sessionIdOption);
        deleteCommand.SetHandler((sessionId) => delete(sessionId), sessionIdOption);

        command.AddCommand(listCommand);
        command.AddCommand(deleteCommand);
        return command;
    }

    private static async Task<int> ExecuteListInScopeAsync(IServiceScopeFactory scopeFactory, string? projectFilter, bool json)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var command = scope.ServiceProvider.GetRequiredService<SessionsCommand>();
        return await command.ListAsync(projectFilter, json);
    }

    private static async Task ExecuteDeleteInScopeAsync(
        IServiceScopeFactory scopeFactory,
        string? sessionId)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var command = scope.ServiceProvider.GetRequiredService<SessionsCommand>();
        await command.DeleteAsync(sessionId);
    }

    /// <summary>
    /// 执行命令
    /// </summary>
    public async Task<int> ListAsync(string? projectFilter = null, bool json = false)
    {
        ProjectRecord? project = null;
        if (!string.IsNullOrWhiteSpace(projectFilter))
        {
            project = await new JsonProjectStore().ResolveAsync(projectFilter);
            if (project == null)
            {
                Console.Error.WriteLine(CliStrings.Format("ProjectNotFoundFormat", projectFilter));
                return 1;
            }
        }

        // --json 是宿主投影：跳过交互分页，输出过滤后的全量
        if (json)
        {
            var all = await GetAllAsync(project);
            Console.WriteLine(JsonSerializer.Serialize(
                all.Select(ToJsonItem).ToList(), JsonOutputOptions));
            return 0;
        }

        var pageIndex = 0;
        var sessions = await GetPageAsync(pageIndex, project);

        if (Console.IsInputRedirected || Console.IsOutputRedirected || sessions.Count == 0)
        {
            _renderer.ShowSessions(sessions);
            return 0;
        }

        var reachedEnd = sessions.Count < PageSize;
        while (true)
        {
            _renderer.ShowSessions(sessions, pageIndex + 1, interactive: true, reachedEnd: reachedEnd);

            var key = Console.ReadKey(intercept: true).Key;
            if (key is ConsoleKey.Q or ConsoleKey.Escape)
            {
                break;
            }

            if (key is ConsoleKey.UpArrow or ConsoleKey.PageUp)
            {
                if (pageIndex == 0)
                {
                    continue;
                }

                pageIndex--;
                sessions = await GetPageAsync(pageIndex, project);
                reachedEnd = sessions.Count < PageSize;
                continue;
            }

            if (key is not (ConsoleKey.DownArrow or ConsoleKey.PageDown) || reachedEnd)
            {
                continue;
            }

            var nextPage = await GetPageAsync(pageIndex + 1, project);
            if (nextPage.Count == 0)
            {
                reachedEnd = true;
                continue;
            }

            pageIndex++;
            sessions = nextPage;
            reachedEnd = sessions.Count < PageSize;
        }

        return 0;
    }

    public async Task DeleteAsync(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            _renderer.ShowError(CliStrings.SessionIdEmpty);
            return;
        }

        var session = await _storage.GetMainSessionAsync(sessionId);
        if (session == null)
        {
            _renderer.ShowWarning(CliStrings.Format("SessionNotFoundFormat", Markup.Escape(sessionId)));
            return;
        }

        await _storage.DeleteSessionAsync(sessionId);
        _renderer.ShowSuccess(CliStrings.Format("SessionDeletedFormat", Markup.Escape(sessionId)));
    }

    private async Task<List<SessionRecord>> GetPageAsync(int pageIndex, ProjectRecord? project = null)
    {
        if (project == null)
        {
            return await _storage.GetSessionsAsync(offset: pageIndex * PageSize, limit: PageSize);
        }

        // 按项目过滤：内存过滤 + 分页（历史会话兜底匹配见 MatchesProject）
        var filtered = await GetAllAsync(project);
        return filtered
            .Skip(pageIndex * PageSize)
            .Take(PageSize)
            .ToList();
    }

    private async Task<List<SessionRecord>> GetAllAsync(ProjectRecord? project)
    {
        var all = await _storage.GetSessionsAsync(offset: 0, limit: int.MaxValue);
        return project == null
            ? all
            : all.Where(session => MatchesProject(session, project)).ToList();
    }

    private static bool MatchesProject(SessionRecord session, ProjectRecord project)
    {
        if (string.Equals(session.ProjectId, project.Id, StringComparison.Ordinal))
        {
            return true;
        }

        // 兼容历史会话：ProjectId 未记录时按归一化路径匹配
        return session.ProjectId is null
            && !string.IsNullOrEmpty(session.WorkDir)
            && PathNormalizer.Matches(session.WorkDir, project.Path);
    }

    private static SessionJsonItem ToJsonItem(SessionRecord session) => new(
        session.Id,
        session.Title,
        session.Model,
        session.Provider,
        session.WorkDir,
        session.ProjectId,
        session.MessageCount,
        session.CreatedAt,
        session.UpdatedAt);

    private static readonly JsonSerializerOptions JsonOutputOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>sessions list --json 投影契约（camelCase 字段名由测试锁定）。</summary>
public sealed record SessionJsonItem(
    string Id,
    string? Title,
    string Model,
    string Provider,
    string? WorkDir,
    string? ProjectId,
    int MessageCount,
    DateTime CreatedAt,
    DateTime UpdatedAt);
