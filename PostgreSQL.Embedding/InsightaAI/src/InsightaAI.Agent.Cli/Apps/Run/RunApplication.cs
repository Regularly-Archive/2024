using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Hooks;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Context;
using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Diagnostics;
using InsightaAI.Agent.Extensions;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.Local;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.Logging;
using System.Text;

namespace InsightaAI.Agent.Cli.Run;

/// <summary>
/// Executes one non-interactive Agent turn while preserving the real Agent runtime and the
/// existing <see cref="AgentEvent"/> stream. The JSONL writer is only a transport boundary.
/// </summary>
public sealed class RunApplication
{
    private static readonly string[] SkillToolNames = ["activate_skill", "list_skills"];
    private static readonly string[] McpToolNames = ["list_mcp_tools", "activate_mcp_tool", "deactivate_mcp_tool"];
    private static readonly string[] MemoryToolNames =
        ["save_memory", "update_memory", "delete_memory", "search_memory", "get_user_profile"];
    private static readonly string[] TodoToolNames = InsightaAI.Agent.Tools.BuiltIn.TodoToolNames.All.ToArray();
    private static readonly string[] NonInteractiveDefaultDeniedTools =
    [
        "ask_user", /*.. DelegationToolNames.All,*/ "bash", "write_file", "edit_file", "web_fetch", "web_search",
        .. SkillToolNames,
        .. McpToolNames,
        .. MemoryToolNames,
        .. TodoToolNames
    ];

    // 项目注册表（~/.insighta/projects.json）：新建会话时按归一化 workdir upsert 并记录 ProjectId
    private static readonly InsightaAI.Agent.Cli.Services.JsonProjectStore ProjectStore = new();

    private readonly IMessageStorage _storage;
    private readonly IAgentFactory _agentFactory;
    private readonly InsightaAI.LLM.LlmClientFactory _llmClientFactory;
    private readonly CliConfig _config;
    private readonly AuthConfig _auth;
    private readonly Func<AuthConfig, string?, ILlmClient> _clientFactory;
    private readonly Func<string, CancellationToken, ValueTask<SubagentDefinition?>> _profileResolver;

    public RunApplication(
        IMessageStorage storage,
        IAgentFactory agentFactory,
        InsightaAI.LLM.LlmClientFactory llmClientFactory,
        CliConfig config,
        AuthConfig? auth = null,
        Func<AuthConfig, string?, ILlmClient>? clientFactory = null,
        Func<string, CancellationToken, ValueTask<SubagentDefinition?>>? profileResolver = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(agentFactory);
        ArgumentNullException.ThrowIfNull(llmClientFactory);
        ArgumentNullException.ThrowIfNull(config);
        _storage = storage;
        _agentFactory = agentFactory;
        _llmClientFactory = llmClientFactory;
        _config = config;
        _auth = auth ?? AuthConfig.Load();
        _clientFactory = clientFactory ?? ((credentials, modelReference) => modelReference is null
            ? Services.LlmClientFactory.Create(llmClientFactory, credentials, _config)
            : Services.LlmClientFactory.Create(llmClientFactory, credentials, _config, modelReference));
        _profileResolver = profileResolver ?? ((profileId, cancellationToken) =>
            new LocalSubagentDefinitionStore().FindAsync(profileId, cancellationToken));
    }

    public async Task<RunExecutionResult> ExecuteAsync(
        RunRequest request,
        TextWriter stdout,
        CancellationToken cancellationToken = default,
        TextReader? stdin = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(stdout);

        var writer = new RunJsonlWriter(stdout);
        Agent? agent = null;
        ILlmClient? client = null;
        string? sessionId = null;
        AgentResult? result = null;
        IpcPermissionHook? ipcHook = null;
        IpcAskChannel? ipcAsk = null;

        try
        {
            ValidateRequest(request);
            ValidateConfig();
            ApplyWorkDir(request);
            cancellationToken.ThrowIfCancellationRequested();

            AgentCreationOptions options;
            ChatSession session;
            if (!string.IsNullOrWhiteSpace(request.ProfileId))
            {
                var resolved = await ResolveProfileAsync(request, _auth, cancellationToken).ConfigureAwait(false);
                client = resolved.Client;
                options = resolved.Options;
                // profile 会话锁定 profile 模型：resume 时校验记录一致（copy-on-create 快照 primary）
                session = await GetSessionAsync(
                    request.SessionId,
                    options.Model,
                    _config.BuildInitialModelOverrides(GetModelReference(options.Model.ModelId)),
                    validateModel: true,
                    cancellationToken).ConfigureAwait(false);
                sessionId = session.SessionId;
                options = options with { SessionId = session.SessionId };
            }
            else
            {
                var toolRegistry = request.Permission == RunPermissionMode.Ipc
                    ? CreateHostToolRegistry()
                    : CreateDefaultRunToolRegistry();
                if (request.Permission == RunPermissionMode.Ipc)
                {
                    ipcAsk = new IpcAskChannel(writer, IpcPermissionTimeout);
                    toolRegistry.Register(new AskUserTool(ipcAsk.AskAsync));
                }

                // 会话级模型变更（设计 §6.2 v2，验收 P1/P2；thinking 对称落盘见交接 A-1/M2）：
                // 显式 --model / --thinking 落入会话记录；overrides 只存偏离全局的状态，
                // secondary/vision 留空跟随全局。--thinking default 规范化为清除 override
                //（与 sessions update --thinking default 的既有行为一致，评审 M2）。
                if (request.Model is not null)
                {
                    _config.EnsureModelUsable(_auth, request.Model, "run --model");
                }
                var snapshotModel = request.Model is not null
                    ? _config.GetModel(request.Model)
                    : _config.GetModel(_config.PrimaryModel);
                var persistedThinking = request.Thinking == ReasoningPreference.Default
                    ? null
                    : request.Thinking;
                var createOverrides = request.Model is null && persistedThinking is null
                    ? null
                    : new ModelSelectionSet { Primary = { Model = request.Model, Thinking = persistedThinking } };
                session = await GetSessionAsync(
                    request.SessionId,
                    snapshotModel,
                    createOverrides,
                    validateModel: false,
                    cancellationToken).ConfigureAwait(false);
                sessionId = session.SessionId;

                // 已存在会话时，显式 --model / --thinking 与记录不一致则以参数更新（含顶层兼容字段同步）；
                // 未带参数的一侧保持会话记录不动。--thinking default 持久化为清除 override（评审 M2）。
                var overrides = session.ModelOverrides;
                var effectivePrimary = overrides?.Primary.Model
                    ?? $"{session.Provider}/{session.Model}";
                var effectiveThinking = overrides?.Primary.Thinking;
                var targetThinking = request.Thinking == ReasoningPreference.Default
                    ? null
                    : request.Thinking;
                var modelChanged = request.Model is not null
                    && !string.Equals(effectivePrimary, request.Model, StringComparison.OrdinalIgnoreCase);
                var thinkingChanged = request.Thinking is not null
                    && effectiveThinking != targetThinking;
                if (modelChanged || thinkingChanged)
                {
                    var set = overrides ?? new ModelSelectionSet();
                    if (modelChanged)
                        set.Primary.Model = request.Model;
                    if (thinkingChanged)
                        set.Primary.Thinking = targetThinking;
                    await session.UpdateModelOverridesAsync(set).ConfigureAwait(false);
                }

                // 解析链（设计 §5.3）：run 覆盖 > 会话记录 > 全局 model_defaults > 主模型兜底
                var (primaryEntry, primaryThinking, secondaryRef, visionRef, primaryKey) = ResolveModelSelections(session, request);
                // 客户端与模型名必须同源：按解析出的 primary 建 LLM 客户端，
                // 避免会话 overrides / --model 指向其他 provider 时仍用全局主模型的客户端（智谱 1211 错配）
                client = _clientFactory(_auth, primaryKey);
                options = new AgentCreationOptions
                {
                    Config = _config,
                    Auth = _auth,
                    LlmClient = client,
                    Model = primaryEntry,
                    ToolRegistry = toolRegistry,
                    SkillRegistry = CreateSkillRegistry(),
                    SummaryService = CreateSummaryService(_auth, modelReference: secondaryRef),
                    McpRegistry = CreateMcpRegistry(),
                    EnableInteractiveToolPermission = false,
                    ThinkingPreference = primaryThinking,
                    VisionModelOverride = visionRef,
                    SessionId = session.SessionId
                };

                RegisterDelegationTool(toolRegistry, options);
            }

            // The host (desktop) refreshes its session list as soon as the run completes, so
            // unlike chat's fire-and-forget the title must exist before the main turn starts:
            // run.started already carries the fresh title and the list never shows a fallback.
            await GenerateTitleBeforeRunAsync(session, options.SummaryService, request.Input, cancellationToken)
                .ConfigureAwait(false);

            agent = await _agentFactory.CreateAsync(options, cancellationToken).ConfigureAwait(false);

            if (request.Permission == RunPermissionMode.Ipc)
            {
                ipcHook = new IpcPermissionHook(writer, IpcPermissionTimeout);
                agent.AddHook(ipcHook);
                // Console.In.ReadLineAsync() is sync-under-the-covers (SyncTextReader →
                // Kernel32.ReadFile); awaiting it inline would pin the whole ExecuteAsync
                // continuation chain on a blocking stdin read. Park the reader on the
                // thread pool so ExecuteAsync can proceed to RunStartedAsync.
                // stdin 编码必须显式 UTF-8：Console.In 跟随 Console.InputEncoding，
                // Windows 中文系统默认 CP936/GBK，会把宿主写来的 UTF-8 帧解码成乱码。
                // 不设全局 InputEncoding，避免波及交互模式（WindowsVtPromptInputSource）。
                _ = Task.Run(() => StartPermissionResponseReaderAsync(
                    stdin ?? new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: false),
                    ipcHook, ipcAsk!, cancellationToken));
            }

            // Effective reasoning preference: ResolveModelSelections already merged
            // --thinking > session override > global defaults; profile runs pin the
            // model default. Null normalizes to Default so the host UI always gets a
            // concrete slot and can mirror it via --thinking on the next run.
            var parsedThinking = options.ThinkingPreference ?? ReasoningPreference.Default;
            await writer.RunStartedAsync(
                session.SessionId,
                options.Model.ModelId,
                session.Provider,
                parsedThinking.ToString().ToLowerInvariant(),
                request.ProfileId,
                session.CreatedAt,
                session.Title,
                cancellationToken).ConfigureAwait(false);

            var context = new AgentContext
            {
                SessionId = session.SessionId,
                History = await session.GetLlmHistoryAsync().ConfigureAwait(false)
            };

            await foreach (var agentEvent in agent.RunStreamAsync(request.Input, context, cancellationToken)
                .ConfigureAwait(false))
            {
                await writer.AgentEventAsync(agentEvent, cancellationToken).ConfigureAwait(false);
                if (agentEvent is AgentTurnEndEvent ended)
                    result = ended.Result;
            }

            var exitCode = result?.Status == AgentStatus.Completed
                ? ExitCodes.Success
                : result?.Status == AgentStatus.Aborted
                    ? ExitCodes.Cancelled
                    : ExitCodes.Failed;

            await writer.RunCompletedAsync(sessionId, result, exitCode, cancellationToken).ConfigureAwait(false);
            return new RunExecutionResult
            {
                ExitCode = exitCode,
                SessionId = sessionId,
                Status = result?.Status
            };
        }
        catch (OperationCanceledException)
        {
            await writer.RunCompletedAsync(sessionId, result, ExitCodes.Cancelled, CancellationToken.None)
                .ConfigureAwait(false);
            return new RunExecutionResult
            {
                ExitCode = ExitCodes.Cancelled,
                SessionId = sessionId,
                Status = result?.Status ?? AgentStatus.Aborted
            };
        }
        catch (Exception exception)
        {
            await writer.RunFailedAsync(sessionId, exception.Message, ExitCodes.Failed, CancellationToken.None)
                .ConfigureAwait(false);
            return new RunExecutionResult
            {
                ExitCode = ExitCodes.Failed,
                SessionId = sessionId
            };
        }
        finally
        {
            ipcHook?.CancelAll();
            ipcAsk?.CancelAll();
            agent?.Dispose();
            client?.Dispose();
        }
    }

    /// <summary>Max time a tool call may stay suspended waiting for a host decision.</summary>
    private static readonly TimeSpan IpcPermissionTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Max time title generation may delay the main turn.</summary>
    private static readonly TimeSpan TitleGenerationBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Generates the session title within a bounded budget before the main turn starts.
    /// Best-effort: sessions without a title stay unnamed on timeout and a later resume
    /// run retries; an existing title (resumed sessions) skips generation entirely.
    /// </summary>
    private static async Task GenerateTitleBeforeRunAsync(
        ChatSession session, ISummaryService summaryService, string input, CancellationToken cancellationToken)
    {
        try
        {
            await session.GenerateTitleIfNeededAsync(summaryService, input)
                .WaitAsync(TitleGenerationBudget, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The abandoned task must not keep delaying the run; the title simply stays unset.
        }
    }

    private static async Task StartPermissionResponseReaderAsync(
        TextReader stdin,
        IpcPermissionHook hook,
        IpcAskChannel askChannel,
        CancellationToken cancellationToken)
    {
        try
        {
            while (await stdin.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                // One line, one owner: try approval decisions first, then user answers.
                if (!hook.TryCompleteLine(line))
                    askChannel.TryCompleteLine(line);
            }
        }
        catch (OperationCanceledException)
        {
            // Run shutting down; the finally below denies all pending requests.
        }
        catch (Exception)
        {
            // stdin broke: the host is gone. Deny everything so no tool call can hang.
        }
        finally
        {
            hook.CancelAll();
            askChannel.CancelAll();
        }
    }

    private async Task<ResolvedProfile> ResolveProfileAsync(
        RunRequest request,
        AuthConfig auth,
        CancellationToken cancellationToken)
    {
        var definition = await _profileResolver(request.ProfileId!, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Subagent profile '{request.ProfileId}' was not found.");
        if (definition is not InsightaSubagentDefinition insightaDefinition)
            throw new InvalidOperationException(
                $"Run profile '{request.ProfileId}' is not an Insighta subagent definition.");

        var modelReference = insightaDefinition.Model ?? _config.PrimaryModel;
        var model = _config.GetModel(modelReference);
        var client = _clientFactory(auth, modelReference);

        var hostTools = CreateHostToolRegistry();
        var toolRegistry = CreateProfileToolRegistry(
            hostTools,
            insightaDefinition,
            request.AllowedToolNames);

        var options = new AgentCreationOptions
        {
            Config = _config,
            Auth = auth,
            LlmClient = client,
            Model = model,
            ToolRegistry = toolRegistry,
            SkillRegistry = CreateSkillRegistry(),
            SummaryService = CreateSummaryService(auth, modelReference),
            McpRegistry = CreateMcpRegistry(),
            EnableInteractiveToolPermission = false,
            AgentConfigOverride = CreateProfile(insightaDefinition, model)
        };

        return new ResolvedProfile(client, options);
    }

    private async Task<ChatSession> GetSessionAsync(
        string? sessionId,
        ModelEntry model,
        ModelSelectionSet? createOverrides,
        bool validateModel,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var existing = await ChatSession.LoadAsync(_storage, sessionId).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Session '{sessionId}' was not found.");
            // 仅 profile 分支校验模型一致性（profile 锁模型）；普通 run 的单次覆盖是合法场景（§5.2）。
            if (validateModel && !string.Equals(existing.Model, model.ModelId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Session '{sessionId}' uses model '{existing.Model}', but run profile resolved '{model.ModelId}'.");
            }
            // 校准进程工作目录到会话所属项目（AGENTS.md / bash 基准）；
            // 目录缺失时保留当前 CWD，stdout 是协议流，不额外告警。
            SessionWorkDir.TryRestore(existing.WorkDir);
            return existing;
        }

        var provider = CliConfig.ParseModelReference(
            GetModelReference(model.ModelId)).ProviderName;
        var workDir = Directory.GetCurrentDirectory();
        var project = await ProjectStore.UpsertAsync(workDir).ConfigureAwait(false);
        var record = await _storage.CreateSessionAsync(
            model.ModelId,
            provider,
            userId: AgentFactory.GetOrCreateUserId(),
            workDir: workDir,
            projectId: project.Id,
            modelOverrides: createOverrides).ConfigureAwait(false);
        return new ChatSession(_storage, record);
    }

    /// <summary>
    /// 模型解析链（设计 §5.3）：run 覆盖 > 会话 model_overrides > 全局 model_defaults > 主模型兜底。
    /// 旧记录（model_overrides 缺失）primary 从 Model/Provider 拼 key 映射（§6.5）；
    /// secondary 无条件兜底 primary；vision 兜底 primary 但必查 DeclaresMultimodal（§3.5），
    /// 显式非 multimodal 时拒绝 fallback（vision 返回 null，read_image 报"主模型不支持图像，请配置视觉模型"）。
    /// 产出模型统一过 EnsureModelUsable。
    /// </summary>
    private (ModelEntry Primary, ReasoningPreference? PrimaryThinking, string? SecondaryRef, string? VisionRef, string PrimaryKey)
        ResolveModelSelections(ChatSession session, RunRequest request)
    {
        var sessionSet = session.ModelOverrides;
        var globalSet = _config.ModelDefaults;

        // 旧记录映射（§6.5）：无 model_overrides 时 primary 会话来源 = provider/model 拼接
        var sessionPrimary = sessionSet?.Primary.Model
            ?? (sessionSet is null ? $"{session.Provider}/{session.Model}" : null);

        // ---- primary：无兜底，缺失即启动报错 ----
        var primaryKey = request.Model ?? sessionPrimary ?? _config.PrimaryModel;
        var primarySource = request.Model is not null ? "--model"
            : sessionPrimary is not null ? "session model" : "primary_model";
        var (_, primaryEntry) = _config.EnsureModelUsable(_auth, primaryKey, primarySource);
        // run --thinking 显式传参（含 Default）总是最高优先级：Default 短路回落、强制模型默认；
        // 仅当未传参（null）时才会话 override → 全局 model_defaults。
        var primaryThinking = request.Thinking
            ?? sessionSet?.Primary.Thinking
            ?? globalSet.Primary.Thinking;

        // ---- secondary：无条件兜底 primary ----
        var secondaryKey = request.SecondaryModel ?? sessionSet?.Secondary.Model ?? globalSet.Secondary.Model;
        string? secondaryRef;
        if (secondaryKey is null)
        {
            secondaryRef = primaryKey;
        }
        else
        {
            var secondarySource = request.SecondaryModel is not null ? "--secondary-model"
                : sessionSet?.Secondary.Model is not null ? "session model" : "secondary_model";
            _config.EnsureModelUsable(_auth, secondaryKey, secondarySource);
            secondaryRef = secondaryKey;
        }

        // ---- vision：fallback primary 必查 DeclaresMultimodal，显式非 multimodal 拒绝 fallback ----
        var visionKey = request.VisionModel ?? sessionSet?.Vision.Model ?? globalSet.Vision.Model;
        string? visionRef;
        if (visionKey is not null)
        {
            var visionSource = request.VisionModel is not null ? "--vision-model"
                : sessionSet?.Vision.Model is not null ? "session model" : "vision_model";
            _config.EnsureModelUsable(_auth, visionKey, visionSource);
            visionRef = visionKey;
        }
        else
        {
            visionRef = CliConfig.DeclaresMultimodal(primaryEntry) == false ? null : primaryKey;
        }

        return (primaryEntry, primaryThinking, secondaryRef, visionRef, primaryKey);
    }

    private string GetModelReference(string modelId)
    {
        if (!string.IsNullOrWhiteSpace(_config.PrimaryModel) &&
            string.Equals(_config.GetModel(_config.PrimaryModel).ModelId, modelId, StringComparison.Ordinal))
        {
            return _config.PrimaryModel;
        }

        return _config.Models.FirstOrDefault(pair =>
            string.Equals(pair.Value.ModelId, modelId, StringComparison.Ordinal)).Key
            ?? throw new InvalidOperationException($"Model '{modelId}' is not configured.");
    }

    private ToolRegistry CreateDefaultRunToolRegistry()
    {
        var registry = new ToolRegistry();
        if (_config.EnableBuiltInTools)
            registry.AddBuiltInTools(parallelToolExecution: _config.ParallelToolExecution);

        return registry.Exclude(NonInteractiveDefaultDeniedTools);
    }

    private ToolRegistry CreateHostToolRegistry()
    {
        var registry = new ToolRegistry();
        if (_config.EnableBuiltInTools)
            registry.AddBuiltInTools(parallelToolExecution: _config.ParallelToolExecution);

        // ask_user is intentionally not excluded: it is not part of AddBuiltInTools, and IPC mode
        // registers it explicitly with an IPC-backed handler. Excluded names also reject later
        // Register() calls, so keeping it here would block the IPC registration.
        // 这里取消了对 delegate 以及 delegate_batch 的限制处理
        return registry;
        //return registry.Exclude(DelegationToolNames.All);
    }

    private static ToolRegistry CreateProfileToolRegistry(
        ToolRegistry hostTools,
        InsightaSubagentDefinition definition,
        IReadOnlyList<string>? allowedToolNames)
    {
        var permitted = definition.ToolNames.AsEnumerable();
        if (allowedToolNames is not null)
        {
            var allowed = allowedToolNames.Distinct(StringComparer.Ordinal).ToArray();
            var unknown = allowed.Except(definition.ToolNames, StringComparer.Ordinal).ToArray();
            if (unknown.Length > 0)
            {
                throw new InvalidOperationException(
                    $"--allowed-tools includes {string.Join(", ", unknown.Select(name => $"'{name}'"))}, " +
                    $"but profile '{definition.Id}' does not allow it.");
            }

            permitted = permitted.Where(allowed.Contains);
        }

        var registry = new ToolRegistry();
        foreach (var toolName in permitted.Distinct(StringComparer.Ordinal))
        {
            var tool = hostTools.GetExecutor(toolName)
                ?? throw new InvalidOperationException(
                    $"Subagent profile '{definition.Id}' requests unavailable tool '{toolName}'.");
            registry.Register(tool);
        }

        return registry;
    }

    private static AgentConfig CreateProfile(InsightaSubagentDefinition definition, ModelEntry model)
    {
        var excludedToolNames = CreateExcludedToolNames(definition.Capabilities);
        return new AgentConfig
        {
            Id = definition.Id,
            Name = definition.Name,
            Model = model.ModelId,
            CustomInstructions = AppendRuntimeConstraints(definition.Instructions, excludedToolNames),
            MaxTokens = definition.MaxTokens,
            MaxToolRounds = definition.MaxToolRounds ?? 15,
            IncludeProjectInstructions = definition.IncludeProjectInstructions,
            ExcludedToolNames = excludedToolNames
        };
    }

    private static IReadOnlyList<string> CreateExcludedToolNames(InsightaSubagentCapabilities requested)
    {
        var excluded = new List<string>(DelegationToolNames.All);
        AddGroupWhenUnavailable(excluded, requested.EnableSkills, SkillToolNames);
        AddGroupWhenUnavailable(excluded, requested.EnableMcp, McpToolNames);
        AddGroupWhenUnavailable(excluded, requested.EnableMemory, MemoryToolNames);
        // todo 工具随会话语义走：子代理无会话清单语义，始终排除（与 CliInsightaSubagentAdapter 同源名单）
        excluded.AddRange(TodoToolNames);
        return excluded;
    }

    private static void AddGroupWhenUnavailable(
        List<string> excluded,
        bool requested,
        IReadOnlyList<string> toolNames)
    {
        if (!requested)
            excluded.AddRange(toolNames);
    }

    private static string AppendRuntimeConstraints(
        string instructions,
        IReadOnlyList<string> excludedToolNames)
    {
        var constraints = new List<string>
        {
            "This invocation cannot delegate work to another agent.",
            "This invocation is non-interactive; no tool approval prompt is available."
        };
        if (IsGroupExcluded(excludedToolNames, SkillToolNames))
            constraints.Add("Skill tools are unavailable. Do not attempt to list or activate skills.");
        if (IsGroupExcluded(excludedToolNames, McpToolNames))
            constraints.Add("MCP tools are unavailable. Do not attempt to discover or activate MCP tools.");
        if (IsGroupExcluded(excludedToolNames, MemoryToolNames))
            constraints.Add("Memory tools are unavailable. Do not attempt to search or change memories.");
        if (IsGroupExcluded(excludedToolNames, TodoToolNames))
            constraints.Add("Todo tools are unavailable. Do not attempt to read or write the session task list.");
        constraints.Add("Use only the tools exposed in this invocation.");

        var section = "### Runtime constraints\n" +
            string.Join("\n", constraints.Select(constraint => $"- {constraint}"));
        return string.IsNullOrWhiteSpace(instructions)
            ? section
            : $"{instructions.TrimEnd()}\n\n{section}";
    }

    private static bool IsGroupExcluded(
        IReadOnlyList<string> excludedToolNames,
        IReadOnlyList<string> group)
    {
        return group.All(excludedToolNames.Contains);
    }

    private static SkillRegistry CreateSkillRegistry()
    {
        var registry = new SkillRegistry();
        // 就近原则：项目级 Skills 先注册，同名时项目生效、全局被遮蔽
        if (Directory.Exists(CliConfig.ProjectSkillsDir))
            registry.RegisterProvider(new InsightaAI.Agent.Skills.Local.LocalSkillProvider(CliConfig.ProjectSkillsDir));
        if (Directory.Exists(CliConfig.GlobalSkillsDir))
            registry.RegisterProvider(new InsightaAI.Agent.Skills.Local.LocalSkillProvider(CliConfig.GlobalSkillsDir));
        return registry;
    }

    private static McpRegistry? CreateMcpRegistry()
    {
        var globalPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".agents", "mcp.json");
        var projectPath = Path.Combine(Directory.GetCurrentDirectory(), ".agents", "mcp.json");
        if (!File.Exists(globalPath) && !File.Exists(projectPath))
            return null;

        var registry = new McpRegistry(new SimpleMcpConnectionPool());
        if (File.Exists(globalPath))
            registry.RegisterProvider(new InsightaAI.Agent.Mcp.Local.JsonMcpServerProvider(globalPath));
        if (File.Exists(projectPath))
            registry.RegisterProvider(new InsightaAI.Agent.Mcp.Local.JsonMcpServerProvider(projectPath));
        return registry;
    }

    private ISummaryService CreateSummaryService(
        AuthConfig auth, string? modelReference = null, string? secondaryModel = null)
    {
        // secondaryModel 覆盖 config secondary_model：校验后仍以模型引用（provider/model key）传递
        if (secondaryModel is not null && modelReference is null)
            _config.EnsureModelUsable(auth, secondaryModel, "--secondary-model");

        var model = modelReference ?? secondaryModel ?? _config.SecondaryModel ?? _config.PrimaryModel;
        return new SummaryService(new SummaryOptions
        {
            Model = model,
            ClientFactory = reference => _clientFactory(auth, reference)
        });
    }

    private void ValidateConfig()
    {
        if (string.IsNullOrWhiteSpace(_config.PrimaryModel))
            throw new InvalidOperationException("Primary model is not configured.");

        // Primary must reference a configured provider and an enabled model.
        _config.EnsureModelUsable(_auth, _config.PrimaryModel, "primary_model");
    }

    private static void ValidateRequest(RunRequest request)
    {
        if (request.AllowedToolNames is not null && string.IsNullOrWhiteSpace(request.ProfileId))
        {
            throw new InvalidOperationException("--allowed-tools requires --profile.");
        }

        if (request.AllowedToolNames is { Count: 0 })
            throw new InvalidOperationException("--allowed-tools requires at least one tool name.");

        var modelOverrides = new (string Name, string? Value)[]
        {
            ("--model", request.Model),
            ("--secondary-model", request.SecondaryModel),
            ("--vision-model", request.VisionModel)
        };
        foreach (var (name, value) in modelOverrides)
        {
            if (!string.IsNullOrWhiteSpace(value) && !string.IsNullOrWhiteSpace(request.ProfileId))
                throw new InvalidOperationException(
                    $"{name} cannot be combined with --profile: profiles pin their own models.");
        }

        if (request.Permission == RunPermissionMode.Ipc && !string.IsNullOrWhiteSpace(request.ProfileId))
            throw new InvalidOperationException(
                "IPC permission mode cannot be combined with --profile: profiles are pre-authorized.");

        if (!string.IsNullOrWhiteSpace(request.WorkDir))
        {
            if (!string.IsNullOrWhiteSpace(request.SessionId))
                throw new InvalidOperationException(
                    "--workdir cannot be combined with --session: a resumed session restores its own work directory.");
            if (!Directory.Exists(request.WorkDir))
                throw new InvalidOperationException($"--workdir '{request.WorkDir}' does not exist.");
        }
    }

    /// <summary>
    /// Applies the requested working directory before session creation, so AGENTS.md loading,
    /// MCP discovery and the recorded session workdir all resolve against it.
    /// </summary>
    private static void ApplyWorkDir(RunRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.WorkDir))
            Directory.SetCurrentDirectory(Path.GetFullPath(request.WorkDir));
    }

    private sealed record ResolvedProfile(ILlmClient Client, AgentCreationOptions Options);

    private void RegisterDelegationTool(ToolRegistry toolRegistry, AgentCreationOptions template)
    {
        // 委派基线（交接 §4 方案 A）：子代理是静态预授权——descriptor 显式声明 toolNames
        // 才授予，不应继承主 Agent 的非交互裁剪名单；主 Agent registry 保持裁剪不动。
        // 复用容器注入的 LlmClientFactory（共享 resilience HttpClient），与 chat 侧同源。
        var delegationTemplate = template with
        {
            ToolRegistry = CreateHostToolRegistry(),
            UserId = AgentFactory.GetOrCreateUserId()
        };

        var adapter = new CliInsightaSubagentAdapter(_agentFactory, _storage, _llmClientFactory, delegationTemplate);
        var piAdapter = new CliPiSubagentAdapter(storage: _storage);
        var dispatcher = new SubagentDispatcher([adapter, piAdapter]);
        var catalog = new LocalSubagentDefinitionStore();
        var handler = new CliSubagentDelegationHandler(catalog, dispatcher, delegationTemplate.UserId!);
        toolRegistry.Register(new DelegateTool(handler));
        toolRegistry.Register(new BatchDelegateTool(handler));
    }
}
