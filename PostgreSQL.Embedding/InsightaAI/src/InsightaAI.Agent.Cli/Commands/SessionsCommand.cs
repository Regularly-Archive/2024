using InsightaAI.Agent.Common;
using System.CommandLine;
using System.CommandLine.Invocation;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.Agent.Cli.Services.Sessions;
using InsightaAI.Agent.Cli.Services.Inbox;
using InsightaAI.Agent.Cli.UI;


using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>
/// sessions 命令 - 查看历史会话
/// </summary>
public class SessionsCommand
{
    private static IProjectStore CreateDefaultProjectStore() =>
        new SqliteProjectStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".insighta", "insighta.db"));
    private const int PageSize = 10;
    private readonly ISessionManager _sessionManager;
    private readonly IProjectStore _projectStore;
    private readonly ILocalInbox? _inbox;
    private readonly ChatRenderer _renderer = new();

    public SessionsCommand(ISessionManager sessionManager, IProjectStore? projectStore = null, ILocalInbox? inbox = null)
    {
        _sessionManager = sessionManager;
        _projectStore = projectStore ?? CreateDefaultProjectStore();
        _inbox = inbox;
    }

    /// <summary>
    /// 创建命令对象
    /// </summary>
    public Command Create()
    {
        return CreateCommand(ListAsync, DeleteAsync, RenameAsync, UpdateAsync);
    }

    /// <summary>
    /// 创建由 DI Scope 执行的命令对象。
    /// </summary>
    public static Command Create(IServiceScopeFactory scopeFactory)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);

        return CreateCommand(
            (filter, json) => ExecuteListInScopeAsync(scopeFactory, filter, json),
            (sessionId, project) => ExecuteDeleteInScopeAsync(scopeFactory, sessionId, project),
            (sessionId, title) => ExecuteRenameInScopeAsync(scopeFactory, sessionId, title),
            (sessionId, model, secondaryModel, visionModel, thinking, clearModel, clearSecondaryModel, clearVisionModel) =>
                ExecuteUpdateInScopeAsync(scopeFactory, sessionId, model, secondaryModel, visionModel, thinking, clearModel, clearSecondaryModel, clearVisionModel));
    }

    private static Command CreateCommand(
        Func<string?, bool, Task<int>> list,
        Func<string?, string?, Task<int>> delete,
        Func<string?, string?, Task<int>> rename,
        Func<string?, string?, string?, string?, string?, bool, bool, bool, Task<int>> update)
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
        var deleteSessionIdOption = new Option<string?>("--sessionId", CliStrings.SessionsDeleteSessionIdOption);
        var deleteProjectOption = new Option<string?>("--project", CliStrings.SessionsDeleteProjectOption);
        deleteCommand.AddOption(deleteSessionIdOption);
        deleteCommand.AddOption(deleteProjectOption);
        deleteCommand.SetHandler(async ctx =>
        {
            var sessionId = ctx.ParseResult.GetValueForOption(deleteSessionIdOption);
            var project = ctx.ParseResult.GetValueForOption(deleteProjectOption);
            ctx.ExitCode = await delete(sessionId, project);
        });

        var renameCommand = new Command("rename", CliStrings.SessionsRenameDescription);
        var renameSessionIdOption = new Option<string?>("--sessionId", CliStrings.SessionsRenameSessionIdOption)
        {
            IsRequired = true
        };
        var titleOption = new Option<string?>("--title", CliStrings.SessionsRenameTitleOption)
        {
            IsRequired = true
        };
        renameCommand.AddOption(renameSessionIdOption);
        renameCommand.AddOption(titleOption);
        renameCommand.SetHandler(async ctx =>
        {
            var sessionId = ctx.ParseResult.GetValueForOption(renameSessionIdOption);
            var title = ctx.ParseResult.GetValueForOption(titleOption);
            ctx.ExitCode = await rename(sessionId, title);
        });

        var updateCommand = new Command("update", CliStrings.SessionsUpdateDescription);
        var updateSessionIdOption = new Option<string?>("--sessionId", CliStrings.SessionsUpdateSessionIdOption);
        var updateModelOption = new Option<string?>("--model", CliStrings.SessionsUpdateModelOption);
        var updateSecondaryModelOption = new Option<string?>("--secondary-model", CliStrings.SessionsUpdateSecondaryModelOption);
        var updateVisionModelOption = new Option<string?>("--vision-model", CliStrings.SessionsUpdateVisionModelOption);
        var updateThinkingOption = new Option<string?>("--thinking", CliStrings.SessionsUpdateThinkingOption);
        var updateClearModelOption = new Option<bool>("--clear-model", CliStrings.SessionsUpdateClearModelOption);
        var updateClearSecondaryModelOption = new Option<bool>("--clear-secondary-model", CliStrings.SessionsUpdateClearSecondaryModelOption);
        var updateClearVisionOption = new Option<bool>("--clear-vision-model", CliStrings.SessionsUpdateClearVisionModelOption);
        updateCommand.AddOption(updateSessionIdOption);
        updateCommand.AddOption(updateModelOption);
        updateCommand.AddOption(updateSecondaryModelOption);
        updateCommand.AddOption(updateVisionModelOption);
        updateCommand.AddOption(updateThinkingOption);
        updateCommand.AddOption(updateClearModelOption);
        updateCommand.AddOption(updateClearSecondaryModelOption);
        updateCommand.AddOption(updateClearVisionOption);
        updateCommand.SetHandler(async (InvocationContext ctx) =>
        {
            var pr = ctx.ParseResult;
            ctx.ExitCode = await update(
                pr.GetValueForOption(updateSessionIdOption),
                pr.GetValueForOption(updateModelOption),
                pr.GetValueForOption(updateSecondaryModelOption),
                pr.GetValueForOption(updateVisionModelOption),
                pr.GetValueForOption(updateThinkingOption),
                pr.GetValueForOption(updateClearModelOption),
                pr.GetValueForOption(updateClearSecondaryModelOption),
                pr.GetValueForOption(updateClearVisionOption));
        });

        command.AddCommand(listCommand);
        command.AddCommand(updateCommand);
        command.AddCommand(deleteCommand);
        command.AddCommand(renameCommand);
        return command;
    }

    private static async Task<int> ExecuteListInScopeAsync(IServiceScopeFactory scopeFactory, string? projectFilter, bool json)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var command = scope.ServiceProvider.GetRequiredService<SessionsCommand>();
        return await command.ListAsync(projectFilter, json);
    }

    private static async Task<int> ExecuteDeleteInScopeAsync(
        IServiceScopeFactory scopeFactory,
        string? sessionId,
        string? project)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var command = scope.ServiceProvider.GetRequiredService<SessionsCommand>();
        return await command.DeleteAsync(sessionId, project);
    }

    private static async Task<int> ExecuteUpdateInScopeAsync(
        IServiceScopeFactory scopeFactory,
        string? sessionId,
        string? model,
        string? secondaryModel,
        string? visionModel,
        string? thinking,
        bool clearModel,
        bool clearSecondaryModel,
        bool clearVisionModel)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var command = scope.ServiceProvider.GetRequiredService<SessionsCommand>();
        return await command.UpdateAsync(sessionId, model, secondaryModel, visionModel, thinking, clearModel, clearSecondaryModel, clearVisionModel);
    }

    private static async Task<int> ExecuteRenameInScopeAsync(
        IServiceScopeFactory scopeFactory,
        string? sessionId,
        string? title)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var command = scope.ServiceProvider.GetRequiredService<SessionsCommand>();
        return await command.RenameAsync(sessionId, title);
    }

    /// <summary>
    /// 执行命令
    /// </summary>
    public async Task<int> ListAsync(string? projectFilter = null, bool json = false)
    {
        ProjectScope? scope = null;
        if (!string.IsNullOrWhiteSpace(projectFilter))
        {
            scope = await ResolveScopeAsync(projectFilter!);
            if (scope == null)
            {
                Console.Error.WriteLine(CliStrings.Format("ProjectNotFoundFormat", projectFilter));
                return 1;
            }
        }

        // --json 是宿主投影：跳过交互分页，输出过滤后的全量
        if (json)
        {
            var all = await GetAllAsync(scope);
            Console.WriteLine(JsonSerializer.Serialize(
                all.Select(SessionJsonItem.FromRecord).ToList(), JsonOutputOptions));
            return 0;
        }

        var pageIndex = 0;
        var sessions = await GetPageAsync(pageIndex, scope);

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
                sessions = await GetPageAsync(pageIndex, scope);
                reachedEnd = sessions.Count < PageSize;
                continue;
            }

            if (key is not (ConsoleKey.DownArrow or ConsoleKey.PageDown) || reachedEnd)
            {
                continue;
            }

            var nextPage = await GetPageAsync(pageIndex + 1, scope);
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

    /// <summary>
    /// 删除会话：--sessionId 单删与 --project 批量删除互斥。
    /// </summary>
    public async Task<int> DeleteAsync(string? sessionId, string? projectFilter = null)
    {
        var hasSessionId = !string.IsNullOrWhiteSpace(sessionId);
        var hasProject = !string.IsNullOrWhiteSpace(projectFilter);
        if (hasSessionId && hasProject)
        {
            _renderer.ShowError(CliStrings.Format("CommonExclusiveOptionsFormat", "--sessionId", "--project"));
            return 1;
        }

        if (!hasSessionId && !hasProject)
        {
            _renderer.ShowError(CliStrings.SessionsDeleteTargetRequired);
            return 1;
        }

        return hasProject
            ? await DeleteByProjectAsync(projectFilter!)
            : await DeleteSingleAsync(sessionId!);
    }

    private async Task<int> DeleteSingleAsync(string sessionId)
    {
        var session = await _sessionManager.GetMainSessionAsync(sessionId);
        if (session == null)
        {
            _renderer.ShowWarning(CliStrings.Format("SessionNotFoundFormat", sessionId));
            return 1;
        }

        try
        {
            await DeleteWithInboxAsync(sessionId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // 存储层文件占用两路：目录删除失败抛 InvalidOperationException；
            // sessions.jsonl 索引重写（AtomicFile 重试耗尽后）抛 IOException/UnauthorizedAccessException
            _renderer.ShowError(CliStrings.Format("SessionsDeleteFileLockedFormat", sessionId));
            return 1;
        }

        _renderer.ShowSuccess(CliStrings.Format("SessionDeletedFormat", sessionId));
        return 0;
    }

    private Task DeleteWithInboxAsync(string sessionId) => _inbox != null && InboxEnvelope.IsKernelId(sessionId)
        ? _inbox.DeleteSessionAsync(sessionId)
        : _sessionManager.DeleteSessionAsync(sessionId);

    private async Task<int> DeleteByProjectAsync(string projectFilter)
    {
        var scope = await ResolveScopeAsync(projectFilter);
        if (scope == null)
        {
            _renderer.ShowError(CliStrings.Format("ProjectNotFoundFormat", projectFilter));
            return 1;
        }

        var sessions = await GetAllAsync(scope);
        var failedIds = new List<string>();
        foreach (var session in sessions)
        {
            try
            {
                await DeleteWithInboxAsync(session.Id);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                // 单个会话失败不阻断批量：锁定的留下（索引仍在），其余继续
                failedIds.Add(session.Id);
            }
        }

        if (failedIds.Count > 0)
        {
            // 有失败则保留项目注册（会话还在，不能解除注册形成孤儿）
            _renderer.ShowWarning(CliStrings.Format(
                "SessionsDeletePartialFailureFormat",
                sessions.Count - failedIds.Count,
                failedIds.Count,
                string.Join(", ", failedIds)));
            return 1;
        }

        if (scope.Project != null)
        {
            await _projectStore.RemoveAsync(scope.Project.Id);
            _renderer.ShowSuccess(CliStrings.Format(
                "SessionsDeleteProjectDoneFormat",
                sessions.Count,
                scope.Project.Id));
        }
        else
        {
            // 未注册路径只清会话，不触碰项目注册表
            _renderer.ShowSuccess(CliStrings.Format(
                "SessionsDeleteProjectPathDoneFormat",
                sessions.Count,
                scope.PathScope!));
        }

        return 0;
    }

    /// <summary>
    /// 重命名会话标题（无条件覆盖）。
    /// </summary>
    /// <summary>
    /// 会话模型切换通道（设计 §7）：只写 model_overrides，不动会话记录的 Model/Provider。
    /// set 与 clear 互斥；thinking 仅作用主模型槽位（§6.4）。
    /// </summary>
    public async Task<int> UpdateAsync(
        string? sessionId,
        string? model,
        string? secondaryModel,
        string? visionModel,
        string? thinking,
        bool clearModel,
        bool clearSecondaryModel,
        bool clearVisionModel)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            _renderer.ShowError(CliStrings.SessionIdEmpty);
            return 1;
        }

        if (!string.IsNullOrWhiteSpace(model) && clearModel)
        {
            _renderer.ShowError(CliStrings.Format("CommonExclusiveOptionsFormat", "--model", "--clear-model"));
            return 1;
        }

        if (!string.IsNullOrWhiteSpace(secondaryModel) && clearSecondaryModel)
        {
            _renderer.ShowError(CliStrings.Format("CommonExclusiveOptionsFormat", "--secondary-model", "--clear-secondary-model"));
            return 1;
        }

        if (!string.IsNullOrWhiteSpace(visionModel) && clearVisionModel)
        {
            _renderer.ShowError(CliStrings.Format("CommonExclusiveOptionsFormat", "--vision-model", "--clear-vision-model"));
            return 1;
        }

        var hasChange = !string.IsNullOrWhiteSpace(model)
            || !string.IsNullOrWhiteSpace(secondaryModel)
            || !string.IsNullOrWhiteSpace(visionModel)
            || !string.IsNullOrWhiteSpace(thinking)
            || clearModel || clearSecondaryModel || clearVisionModel;
        if (!hasChange)
        {
            _renderer.ShowError(CliStrings.Format("SessionsUpdateNothingFormat"));
            return 1;
        }

        InsightaAI.LLM.Models.ReasoningPreference? preference = null;
        if (!string.IsNullOrWhiteSpace(thinking) && !RunCommand.TryParseThinking(thinking, out preference))
        {
            _renderer.ShowError(CliStrings.Format("SessionsUpdateInvalidThinkingFormat", thinking));
            return 1;
        }

        var session = await ChatSession.LoadAsync(_sessionManager, sessionId);
        if (session == null)
        {
            _renderer.ShowError(CliStrings.Format("SessionNotFoundFormat", sessionId));
            return 1;
        }

        // §6.5 旧记录固化：无 model_overrides 的旧会话以 provider/Model 建 primary 基准，避免只改辅助槽位时丢失会话主模型语义。
        // ToModelReference 读取宽容：统一前 chat 会话的 model 列是完整引用（含 '/'），直接用；统一后裸 id 拼接。
        // 此前的无条件拼接对 legacy 行产出 provider/provider/model 双前缀并持久化，resume 双通道必挂（pi review M1）。
        var set = session.ModelOverrides ?? new InsightaAI.Agent.Models.ModelSelectionSet
        {
            Primary = { Model = CliConfig.ToModelReference(session.Model, session.Provider) },
        };

        // 新 key 统一过 EnsureModelUsable（存在性 + enabled + provider）
        var config = CliConfig.Load();
        var auth = AuthConfig.Load();
        try
        {
            if (!string.IsNullOrWhiteSpace(model))
                config.EnsureModelUsable(auth, model!.Trim(), "--model");
            if (!string.IsNullOrWhiteSpace(secondaryModel))
                config.EnsureModelUsable(auth, secondaryModel!.Trim(), "--secondary-model");
            if (!string.IsNullOrWhiteSpace(visionModel))
                config.EnsureModelUsable(auth, visionModel!.Trim(), "--vision-model");
        }
        catch (InvalidOperationException ex)
        {
            _renderer.ShowError(ex.Message);
            return 1;
        }

        if (!string.IsNullOrWhiteSpace(model))
            set.Primary.Model = model!.Trim();
        if (clearModel)
            set.Primary.Model = null;

        // 写入校验（P3）：模型与 provider 配置齐全时，目标主模型必须支持该档位（与运行时
        // ModelReasoningMiddleware 同一判定来源）。配置缺失时放行——历史会话记录的模型可能
        // 已从配置移除，写入侧硬拒会让 thinking 无法调整；运行时仍会兜底拒绝。
        if (preference is { } pref && pref != InsightaAI.LLM.Models.ReasoningPreference.Default)
        {
            var targetModel = set.Primary.Model ?? config.PrimaryModel;
            if (!SupportsThinking(config, auth, targetModel, pref, ModelReasoningCapabilityCatalog.LoadDefault()))
            {
                _renderer.ShowError(CliStrings.Format(
                    "SessionsUpdateThinkingUnsupportedFormat",
                    pref.ToString().ToLowerInvariant(),
                    targetModel ?? string.Empty));
                return 1;
            }
        }

        if (!string.IsNullOrWhiteSpace(thinking))
            set.Primary.Thinking = preference;

        if (!string.IsNullOrWhiteSpace(secondaryModel))
            set.Secondary.Model = secondaryModel!.Trim();
        if (clearSecondaryModel)
            set.Secondary.Model = null;

        if (!string.IsNullOrWhiteSpace(visionModel))
            set.Vision.Model = visionModel!.Trim();
        if (clearVisionModel)
            set.Vision.Model = null;

        await session.UpdateModelOverridesAsync(set);
        _renderer.ShowSuccess(CliStrings.Format("SessionsUpdateDoneFormat", sessionId));
        return 0;
    }

    /// <summary>
    /// 目标主模型是否支持该思考档位（public 供宿主与测试复用）。
    /// 判定门控：模型无条目、provider 无配置或目标为空 → 放行（返回 true）。
    /// </summary>
    public static bool SupportsThinking(
        CliConfig config,
        AuthConfig auth,
        string? targetModel,
        InsightaAI.LLM.Models.ReasoningPreference preference,
        ModelReasoningCapabilityCatalog catalog)
    {
        if (string.IsNullOrWhiteSpace(targetModel)
            || !config.Models.TryGetValue(targetModel, out var entry))
        {
            return true;
        }

        var (providerName, _) = CliConfig.ParseModelReference(targetModel);
        if (!auth.Providers.TryGetValue(providerName, out var provider))
        {
            return true;
        }

        var resolver = new ModelReasoningResolver(targetModel, provider.Adapter, entry, catalog);
        return resolver.Supports(preference);
    }

    /// <summary>
    /// 重命名会话标题（无条件覆盖）。
    /// </summary>
    public async Task<int> RenameAsync(string? sessionId, string? title)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            _renderer.ShowError(CliStrings.SessionIdEmpty);
            return 1;
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            _renderer.ShowError(CliStrings.SessionTitleEmpty);
            return 1;
        }

        var session = await _sessionManager.GetMainSessionAsync(sessionId);
        if (session == null)
        {
            _renderer.ShowWarning(CliStrings.Format("SessionNotFoundFormat", sessionId));
            return 1;
        }

        await _sessionManager.UpdateSessionTitleAsync(sessionId, title);
        _renderer.ShowSuccess(CliStrings.Format("SessionRenamedFormat", sessionId, title));
        return 0;
    }

    private async Task<List<SessionRecord>> GetPageAsync(int pageIndex, ProjectScope? scope = null)
    {
        if (scope == null)
        {
            return await _sessionManager.GetSessionsAsync(offset: pageIndex * PageSize, limit: PageSize);
        }

        // 按项目过滤：内存过滤 + 分页（历史会话兜底匹配见 MatchesProject / MatchesPath）
        var filtered = await GetAllAsync(scope);
        return filtered
            .Skip(pageIndex * PageSize)
            .Take(PageSize)
            .ToList();
    }

    private async Task<List<SessionRecord>> GetAllAsync(ProjectScope? scope)
    {
        var all = await _sessionManager.GetSessionsAsync(offset: 0, limit: int.MaxValue);
        return scope == null
            ? all
            : all.Where(session => MatchesScope(session, scope)).ToList();
    }

    /// <summary>
    /// 解析 --project 目标：注册项目（Id/名称/路径）或未注册路径兜底。
    /// 兜底零匹配时返回 null（防 typo），调用方沿用 ProjectNotFoundFormat。
    /// </summary>
    private async Task<ProjectScope?> ResolveScopeAsync(string projectFilter)
    {
        var project = await _projectStore.ResolveAsync(projectFilter);
        if (project != null)
        {
            return new ProjectScope(project, null);
        }

        // 宿主按工作目录分组的项目可能从未在 CLI 注册（如临时目录）：按归一化路径兜底
        var all = await _sessionManager.GetSessionsAsync(offset: 0, limit: int.MaxValue);
        return all.Any(session => MatchesPath(session, projectFilter))
            ? new ProjectScope(null, projectFilter)
            : null;
    }

    private static bool MatchesScope(SessionRecord session, ProjectScope scope) =>
        scope.Project != null
            ? MatchesProject(session, scope.Project)
            : MatchesPath(session, scope.PathScope!);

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

    private static bool MatchesPath(SessionRecord session, string path) =>
        !string.IsNullOrEmpty(session.WorkDir)
        && PathNormalizer.Matches(session.WorkDir, path);

    /// <summary>--project 解析结果：注册项目或未注册路径兜底作用域。</summary>
    private sealed record ProjectScope(ProjectRecord? Project, string? PathScope);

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
    DateTime UpdatedAt,
    string? ThinkingLevel = null)
{
    /// <summary>
    /// 投影显示实际生效的主模型（设计 §7）：model_overrides 优先，
    /// 为空（旧记录）时回退创建快照字段；provider 同步从生效 key 解析。
    /// model/provider 两列是过渡形态，后期由 model_overrides 成为唯一事实源后移除。
    /// </summary>
    public static SessionJsonItem FromRecord(SessionRecord session)
    {
        string model = session.Model;
        string provider = session.Provider;
        string? thinkingLevel = null;
        if (session.ModelOverrides?.Primary.Model is { } key)
        {
            model = key;
            provider = key.Split('/', 2)[0];
        }

        // 会话级思考档位（小写）；旧记录无 overrides 时为 null（跟随模型默认）
        if (session.ModelOverrides?.Primary.Thinking is { } thinking)
        {
            thinkingLevel = thinking.ToString().ToLowerInvariant();
        }

        return new SessionJsonItem(
            session.Id,
            session.Title,
            model,
            provider,
            session.WorkDir,
            session.ProjectId,
            session.MessageCount,
            session.CreatedAt,
            session.UpdatedAt,
            thinkingLevel);
    }
}
