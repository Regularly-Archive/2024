using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Cli.Services.Inbox;
using InsightaAI.Agent.Cli.Services.Sessions;
using InsightaAI.Agent.Cli.UI;
using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Apps.Chat;

/// <summary>
/// Chat 应用服务 - 处理对话业务流程
/// </summary>
public sealed class ChatApplication : IChatApplication
{
    private const string CommandExit = "/exit";
    private const string CommandQuit = "/quit";
    private const string CommandClear = "/clear";
    private const string CommandModel = "/model";
    private static readonly IReadOnlyList<SlashCommand> SlashCommands =
    [
        new(CommandModel, CliStrings.ChatSlashCommandModelDescription, AcceptsArgument: true),
        new("/compact", CliStrings.ChatSlashCommandCompactDescription, AcceptsArgument: true),
        new(CommandClear, CliStrings.ChatSlashCommandClearDescription),
        new(CommandExit, CliStrings.ChatSlashCommandExitDescription),
        new(CommandQuit, CliStrings.ChatSlashCommandQuitDescription)
    ];

    private readonly ISessionManager _sessionManager;
    private readonly IProjectStore _projectStore;
    private readonly IAgentFactory _agentFactory;
    private readonly InsightaAI.LLM.LlmClientFactory _llmClientFactory;
    private readonly CliConfig _config;
    private readonly CliBootstrap _bootstrap;
    private readonly CliAgentRuntime _runtime;
    private readonly ILocalInbox? _inbox;
    private readonly ChatRenderer _renderer = new();

    public ChatApplication(
        ISessionManager sessionManager,
        IProjectStore projectStore,
        IAgentFactory agentFactory,
        InsightaAI.LLM.LlmClientFactory llmClientFactory,
        CliConfig config,
        CliBootstrap bootstrap,
        CliAgentRuntime? runtime = null,
        ILoggerFactory? loggerFactory = null,
        ILocalInbox? inbox = null,
        InsightaAI.Agent.Storage.Usage.ITokenUsageStore? usageStore = null)

    {
        _sessionManager = sessionManager;
        _projectStore = projectStore;
        _agentFactory = agentFactory;
        _llmClientFactory = llmClientFactory;
        _config = config;
        _bootstrap = bootstrap;
        _inbox = inbox;
        _runtime = runtime ?? new CliAgentRuntime(config, sessionManager, agentFactory, llmClientFactory,
            loggerFactory: loggerFactory, inbox: _inbox, usageStore: usageStore);
    }

    /// <summary>
    /// 执行命令
    /// </summary>
    public async Task<int> ExecuteAsync(string? sessionId, bool continueLast = false, string? workDir = null, PermissionPolicy? policyOverride = null)
    {
        IInboxSessionLock? sessionLock = null;
        try
        {
            return await ExecuteLockedAsync(sessionId, continueLast, workDir, policyOverride, id =>
            {
                if (_inbox == null || !InboxEnvelope.IsKernelId(id))
                    return true;
                try
                {
                    sessionLock = _inbox.AcquireSession(id);
                    return true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    _renderer.ShowError(error.Message);
                    return false;
                }
            });
        }
        finally
        {
            sessionLock?.Dispose();
        }
    }

    private async Task<int> ExecuteLockedAsync(string? sessionId, bool continueLast, string? workDir,
        PermissionPolicy? policyOverride, Func<string, bool> acquireSession)
    {
        var config = _config;
        var auth = AuthConfig.Load();
        // 权限策略是会话级显式决策（2026-11-13 拍板：不入 config.json）——
        // --permission-policy 指定，省略即 Default；full_access 的风险自担语义要求每次可见。
        var permissionPolicy = policyOverride ?? PermissionPolicy.Default;

        if (!string.IsNullOrWhiteSpace(workDir))
        {
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                _renderer.ShowError(CliStrings.ChatWorkdirSessionConflict);
                return 1;
            }

            // 先校验再切换：后续 CWD 读取（AGENTS.md 加载、MCP 发现、-c 查询）都以新目录为基准
            if (!Directory.Exists(workDir))
            {
                _renderer.ShowError(CliStrings.Format("ChatWorkDirMissingFormat", workDir));
                return 1;
            }

            Directory.SetCurrentDirectory(Path.GetFullPath(workDir));
        }

        if (!ValidateConfig(config, auth))
        {
            _renderer.ShowWarning(CliStrings.ChatConfigRequiredHint);
            return 1;
        }

        // 会话级遥测懒加载：仅真正进入 chat 会话才初始化 OTLP exporter，
        // 随会话结束自动 dispose（见 AGENTS.md「Telemetry 会话级懒加载」）
        using var telemetry = InitTelemetry(_bootstrap);

        // 全局 provider 仅服务新建会话快照；resume 场景在会话获取后按 overrides 重新解析
        var (globalProvider, _) = config.ParsePrimaryModel();

        // 创建工具注册表（ask_user 是宿主域交互工具，注册留在 chat 侧；底座池不含它。
        // FullAccess 时降级 no-op 版本，agent 无阻塞等待点）
        var toolRegistry = CreateToolRegistry(permissionPolicy);

        // 创建 SkillRegistry
        var skillRegistry = _runtime.CreateSkillRegistry();
        var availableSkills = await skillRegistry.ListAllSkillsAsync();

        // 创建 McpRegistry
        var mcpRegistry = _runtime.CreateMcpRegistry();

        // userId 先于会话获取：新会话创建经 ISessionManager 落库 user_id（与 run 同构），
        // 不再经 ChatSession.CreateAsync（无 userId 参数，该方法已随本次对齐删除）
        var userId = AgentFactory.GetOrCreateUserId();

        // 获取或创建会话（先获取 sessionId）
        var session = await GetOrCreateSessionAsync(sessionId, continueLast, config, globalProvider, userId, acquireSession);

        if (session == null) return 1;
        if (_inbox != null && InboxEnvelope.IsKernelId(session.SessionId))
        {
            // 与 run 通道对齐：resume 时真注入 pending handoff（reconcileOnly: true 只对账
            // 回执，消息会永远躺在队列里——终端 chat 没有第二个消费点）。落盘的
            // system_injection 消息由首轮 GetLlmHistoryAsync 自然携带进上下文。
            await _inbox.ReceiveAsync(session.SessionId, CancellationToken.None);
            // Same registration rule as run: sending approval goes through the
            // permission gate (policy-aware), no chat-specific in-tool ask.
            toolRegistry.Register(new SessionSendTool(_inbox));
        }

        // 解析有效主模型（设计 §7）：会话 overrides 优先（resume 保留切换），否则全局 primary_model。
        // 客户端与模型名必须同源（§5.3）：按解析出的 primary 建 LLM 客户端
        var primaryRef = session.ModelOverrides?.Primary.Model ?? config.PrimaryModel;
        var primarySource = session.ModelOverrides?.Primary.Model is not null ? "session model" : "primary_model";
        config.EnsureModelUsable(auth, primaryRef, primarySource);
        var (providerName, _) = CliConfig.ParseModelReference(primaryRef);
        var model = config.GetModel(primaryRef);
        // thinking 解析链与 run 对齐（chat 无显式传参层）：会话 override → 全局 model_defaults。
        // 否则 run --thinking / sessions update 落盘的档位在 chat 中被静默无视。
        var primaryThinking = ResolveChatThinking(session, config);

        // 创建 LLM 客户端
        ILlmClient llmClient;
        try
        {
            llmClient = LlmClientFactory.Create(_llmClientFactory, auth, config, primaryRef);
        }
        catch (Exception ex)
        {
            _renderer.ShowError(CliStrings.Format("ChatLlmClientFailedFormat", ex.Message));
            return 1;
        }

        // P5 记忆项目内化：宿主权威解析项目身份（resume 按会话归属回查，新会话按 workDir upsert）
        var project = await ResolveProjectAsync(session);
        if (project != null) await _projectStore.TouchAsync(project.Id);

        // 摘要服务带会话身份（usage-statistics-design.md §3.3 v1.1）：标题生成与压缩摘要记账 source=summary
        var summaryService = _runtime.CreateSummaryService(auth, sessionId: session.SessionId, projectId: project?.Id);

        // 创建 Agent（传入 sessionId 以注册会话记忆钩子）
        var agentOptions = new AgentCreationOptions
        {
            Config = config,
            Auth = auth,
            LlmClient = llmClient,
            Model = model,
            ToolRegistry = toolRegistry,
            SkillRegistry = skillRegistry,
            SummaryService = summaryService,
            McpRegistry = mcpRegistry,
            SessionId = session.SessionId,
            UserId = userId,
            ProjectId = project?.Id,
            ProjectName = project?.Name,
            ThinkingPreference = primaryThinking,
            PermissionPolicy = permissionPolicy
        };
        _runtime.AttachDelegationTools(toolRegistry, agentOptions, auth, CreateChatSubagentChannel(permissionPolicy));
        var agent = await CreateAgentAsync(agentOptions, permissionPolicy);

        // 显示欢迎信息（thinking 归一化为小写档位，null = 模型默认 → default）
        _renderer.ShowWelcome(providerName, model.ModelId, primaryThinking?.ToString().ToLowerInvariant() ?? "default", session.SessionId, toolRegistry.GetDefinitions().Length, availableSkills.Count);
        _renderer.ShowHistory(session.Messages);

        // 运行对话循环
        await RunChatLoopAsync(session, agent, summaryService, config, auth, toolRegistry, skillRegistry, mcpRegistry, userId, permissionPolicy);

        _renderer.ShowInfo(CliStrings.Format("ChatSessionSavedFormat", session.SessionId));
        _renderer.ShowInfo(CliStrings.Format("ChatSessionResumeHintFormat", session.SessionId));
        _renderer.ShowInfo(CliStrings.ChatGoodbye);
        return 0;
    }

    /// <inheritdoc />
    public Task<int> RunAsync(string? sessionId, bool continueLast = false, string? workDir = null, PermissionPolicy? policyOverride = null)
    {
        return ExecuteAsync(sessionId, continueLast, workDir, policyOverride);
    }

    /// <summary>
    /// thinking 解析链与 run 对齐（chat 无显式传参层）：会话 model_overrides → 全局 model_defaults。
    /// 否则 run --thinking / sessions update 落盘的档位在 chat 中被静默无视。
    /// </summary>
    private static ReasoningPreference? ResolveChatThinking(ChatSession session, CliConfig config) =>
        session.ModelOverrides?.Primary.Thinking ?? config.ModelDefaults.Primary.Thinking;

    /// <summary>
    /// 会话级遥测初始化。仅 chat 会话调用；OTLP exporter 设短超时，
    /// 避免无 collector 时 dispose/flush 连接挂起。
    /// </summary>
    private static IDisposable? InitTelemetry(CliBootstrap bootstrap)
    {
        if (!bootstrap.TelemetryEnabled)
            return null;

        var resourceBuilder = ResourceBuilder.CreateDefault()
            .AddService("insighta-cli");

        var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(resourceBuilder)
            .AddSource("InsightaAI.Agent")
            .AddHttpClientInstrumentation()
            .AddOtlpExporter(o =>
            {
                o.Endpoint = new Uri(bootstrap.OtlpEndpoint);
                o.TimeoutMilliseconds = 1000;
            })
            .Build();

        var meterProvider = Sdk.CreateMeterProviderBuilder()
            .SetResourceBuilder(resourceBuilder)
            .AddMeter("InsightaAI.Agent")
            .AddOtlpExporter(o =>
            {
                o.Endpoint = new Uri(bootstrap.OtlpEndpoint);
                o.TimeoutMilliseconds = 1000;
            })
            .Build();

        return new CompositeDisposable(tracerProvider, meterProvider);
    }

    private sealed class CompositeDisposable : IDisposable
    {
        private readonly IDisposable[] _disposables;
        public CompositeDisposable(params IDisposable[] disposables) => _disposables = disposables;
        public void Dispose()
        {
            foreach (var d in _disposables) d.Dispose();
        }
    }

    private async Task RunChatLoopAsync(ChatSession session, Agent agent, ISummaryService summaryService, CliConfig config, AuthConfig auth, ToolRegistry toolRegistry, SkillRegistry skillRegistry, McpRegistry? mcpRegistry, string userId, PermissionPolicy permissionPolicy)
    {
        var currentAgent = agent;
        // 标题生成任务（fire-and-forget 启动，退出前 await）：TryBeginTitleGeneration guard
        // 保证仅首个调用真正执行；后续 prompt 只在拿到未完成任务时覆盖赋值（guard 返回的
        // 已完成 Task 跳过），防止在飞任务被占位引用孤儿化。
        Task titleTask = Task.CompletedTask;

        try
        {
            while (true)
            {
                // 管道/重定向 stdin 下 chat 无输入通道（设计现状：chat 无非交互入口）。
                // 前置判别直接退出——渲染器的真异常不应走到下方 catch 被误诊为
                // "stdin 不可用"（pi review M2）；catch 降级为中途断开的防御深度。
                if (Console.IsInputRedirected)
                {
                    _renderer.ShowWarning(CliStrings.Format("ChatStdinUnavailableFormat", "stdin is redirected"));
                    break;
                }

                // 清空控制台输入缓冲区，防止 agent 执行期间残留的按键（如 ESC）泄漏到 prompt
                while (Terminal.SupportsKeyAvailable && Console.KeyAvailable)
                {
                    Console.ReadKey(intercept: true);
                }

                string? userInput;
                try
                {
                    userInput = _renderer.PromptUser(SlashCommands);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException)
                {
                    // 前置 IsInputRedirected 检查已覆盖管道 stdin 场景；此 catch 只兜输入通道
                    // 中途断开/意外 IO 异常（TODO #29）。OCE 不是这两种异常的子类，
                    // 自然穿透走外层取消语义。
                    _renderer.ShowWarning(CliStrings.Format("ChatStdinUnavailableFormat", ex.Message));
                    break;
                }

                // Ctrl+C cancels the prompt and returns null. Exit the chat session rather than
                // treating it as an empty message and immediately prompting again.
                if (userInput is null)
                    break;

                if (string.IsNullOrWhiteSpace(userInput))
                    continue;

                // MultiLineTextPrompt returns while the caret is still at the end of the submitted
                // input. The first line break closes the user message; the second separates it from
                // the next assistant or system event.
                AnsiConsole.WriteLine();
                AnsiConsole.WriteLine();

                if (userInput.Equals(CommandExit, StringComparison.OrdinalIgnoreCase) ||
                    userInput.Equals(CommandQuit, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (userInput.Equals(CommandClear, StringComparison.OrdinalIgnoreCase))
                {
                    await session.ClearAsync();
                    Terminal.Clear();
                    _renderer.ShowWarning(CliStrings.ChatContextCleared);
                    continue;
                }

                if (userInput.StartsWith("/compact", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleCompactCommandAsync(userInput, currentAgent, session);
                    continue;
                }

                if (userInput.StartsWith(CommandModel, StringComparison.OrdinalIgnoreCase))
                {
                    // 透传会话级策略（ExecuteAsync 解析一次，整条会话不变）：重建 Agent 必须显式
                    // 带上，否则 AgentCreationOptions 默认 Default 会把 FullAccess 会话静默改回审批制。
                    currentAgent = await HandleModelSwitchAsync(userInput, currentAgent, config, auth, session, summaryService, toolRegistry, skillRegistry, mcpRegistry, userId, permissionPolicy);
                    continue;
                }

                // Title generation is auxiliary work. It must not delay the next user prompt
                // after the main agent response has already completed.
                var pendingTitle = session.GenerateTitleIfNeededAsync(summaryService, userInput);
                // TryBeginTitleGeneration guard 让后续调用直接返回已完成 Task：不得覆盖仍在飞的
                // 首个真任务，否则退出时 await 到的是已完成占位，在飞任务成孤儿（标题与 usage 行丢失）。
                if (!pendingTitle.IsCompleted)
                    titleTask = pendingTitle;

                // Inbox 消费（turn 边界，方案 A）：每轮对话前扫描队列，pending handoff 以
                // system_injection 落盘，紧随其后的 GetLlmHistoryAsync 自然携带进本轮上下文。
                // 会话锁由 ExecuteAsync 进程级持有，此处无并发竞争；ReceiveAsync 的 receipt
                // 对账保证已投递消息不重复注入。
                if (_inbox != null && InboxEnvelope.IsKernelId(session.SessionId))
                    await _inbox.ReceiveAsync(session.SessionId, CancellationToken.None);

                // 构建上下文（用户消息由 Agent 自动持久化）
                var context = new AgentContext
                {
                    SessionId = session.SessionId,
                    History = await session.GetLlmHistoryAsync()
                };

                // 执行 Agent（消息持久化由 Agent 经 ISessionManager 自动处理）
                await ExecuteAgentAsync(currentAgent, userInput, context);
            }
        }
        finally
        {
            // 退出前等待标题生成（若已触发）：管道/脚本化 chat 进程秒退会杀掉 fire-and-forget
            // 任务——标题与 source=summary 用量行同生共死；交互场景任务早已完成，此处零等待。
            // 预算 10s 与 run 通道 TitleGenerationBudget 对齐：LLM 挂起时不拖死退出，超时放弃
            // （best-effort，任务放弃继续在飞至进程退出）。
            try
            {
                await titleTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            // 会话退出（正常 break / 异常）统一 drain 当前 agent 的 token 用量写入。
            await currentAgent.FlushAgentEventHooksAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 处理 /model 命令 - 会话内切换模型
    /// </summary>
    private async Task<Agent> HandleModelSwitchAsync(string input, Agent currentAgent, CliConfig config, AuthConfig auth, ChatSession session, ISummaryService summaryService, ToolRegistry toolRegistry, SkillRegistry skillRegistry, McpRegistry? mcpRegistry, string userId, PermissionPolicy permissionPolicy)
    {
        // /model provider/modelId [thinking] — thinking 档位可选，缺省回落 default（清除会话 override）
        var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 3)
        {
            _renderer.ShowWarning(CliStrings.ChatModelUsageHint);
            // 当前生效模型：会话 overrides 优先（与启动解析链一致），否则全局 primary_model
            var currentModel = session.ModelOverrides?.Primary.Model ?? config.PrimaryModel;
            _renderer.ShowInfo(CliStrings.Format("ChatCurrentModelFormat", currentModel));
            if (config.Models.Count > 0)
            {
                // 只列可用模型：enabled 且 provider 已在 auth.json 配置（与 EnsureModelUsable 同语义）
                var available = config.Models.Where(pair =>
                {
                    var slash = pair.Key.IndexOf('/');
                    var providerKey = slash > 0 ? pair.Key[..slash] : pair.Key;
                    return pair.Value.Enabled && auth.Providers.ContainsKey(providerKey);
                }).ToList();
                if (available.Count > 0)
                {
                    _renderer.ShowInfo(CliStrings.ChatAvailableModels);
                    // 同 provider 的模型相邻展示（组间不插空行）；当前模型整行着色突出
                    var grouped = available
                        .Select(pair => (Key: pair.Key, Provider: pair.Key.Contains('/') ? pair.Key[..pair.Key.IndexOf('/')] : pair.Key))
                        .GroupBy(x => x.Provider)
                        .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
                    foreach (var group in grouped)
                    {
                        foreach (var (Key, _) in group)
                        {
                            var marker = Key == currentModel ? CliStrings.ChatCurrentModelMarker : "";
                            if (Key == currentModel)
                                _renderer.ShowMarkup($"  [green]{Markup.Escape(Key)}[/]{Markup.Escape(marker)}");
                            else
                                _renderer.ShowInfo($"  {Key}");
                        }
                    }
                }
            }
            return currentAgent;
        }

        var modelRef = parts[1];

        // 验证 model 引用格式
        string newProviderName, newModelKey;
        try
        {
            (newProviderName, newModelKey) = CliConfig.ParseModelReference(modelRef);
        }
        catch (InvalidOperationException ex)
        {
            _renderer.ShowError(ex.Message);
            return currentAgent;
        }

        // 验证 provider 存在
        if (!auth.Providers.ContainsKey(newProviderName))
        {
            _renderer.ShowError(CliStrings.Format("ChatProviderNotConfiguredFormat", newProviderName));
            return currentAgent;
        }

        // 验证 model 存在
        if (!config.Models.ContainsKey(modelRef))
        {
            _renderer.ShowError(CliStrings.Format("ChatModelNotConfiguredFormat", modelRef));
            return currentAgent;
        }

        var newModel = config.Models[modelRef];

        // 验证模型可用：disabled 的模型不允许切换（避免切过去即请求失败）
        if (!newModel.Enabled)
        {
            _renderer.ShowError(CliStrings.Format("ChatModelDisabledFormat", modelRef));
            return currentAgent;
        }

        // thinking 档位（可选第三个参数）：解析失败即报错；显式 default 等价于清除会话 override。
        // 非 default 档位在切换前预检目标模型支持性（能力目录 + 部署覆盖），不支持则拒绝切换，
        // 与启动/resume 链路的显式报错语义一致，不做静默降级。
        ReasoningPreference? requestedThinking = null;
        if (parts.Length == 3)
        {
            if (!RunCommand.TryParseThinking(parts[2], out requestedThinking))
            {
                _renderer.ShowError(CliStrings.Format(
                    "ChatThinkingInvalidFormat", parts[2], "default, fast, off, balance, deep"));
                return currentAgent;
            }

            // TryParseThinking 对 "default"（及空白）返回 null，语义即"清除 override 回落模型默认"，
            // 因此只有非 null 的档位才需要能力预检。
            if (requestedThinking is { } preference)
            {
                var provider = auth.Providers[newProviderName];
                var resolver = new ModelReasoningResolver(
                    modelRef, provider.Adapter, newModel, ModelReasoningCapabilityCatalog.LoadDefault());
                if (!resolver.Supports(preference))
                {
                    _renderer.ShowError(CliStrings.Format(
                        "ChatThinkingUnsupportedFormat", modelRef, parts[2].ToLowerInvariant()));
                    return currentAgent;
                }
            }
        }

        // 创建新的 LLM 客户端
        ILlmClient newLlmClient;
        try
        {
            newLlmClient = LlmClientFactory.Create(_llmClientFactory, auth, config, modelRef);
        }
        catch (Exception ex)
        {
            _renderer.ShowError(CliStrings.Format("ChatLlmClientFailedFormat", ex.Message));
            return currentAgent;
        }

        // 释放旧 agent 前 drain 未收束的 token 用量写入（/model 切换会替换 agent 实例）。
        await currentAgent.FlushAgentEventHooksAsync().ConfigureAwait(false);
        currentAgent.Dispose();

        // thinking 优先级：显式参数（null 值代表显式 default）> 缺省则沿用会话 override 链。
        var thinkingPreference = parts.Length == 3
            ? requestedThinking
            : ResolveChatThinking(session, config);

        // 用新模型重建 Agent（thinking 与启动/resume 同链：会话 override → 全局 model_defaults；
        // 非 default 档位必须随切换覆盖，否则新模型应用不到当前推理强度）
        var project = await ResolveProjectAsync(session);
        var agentOptions = new AgentCreationOptions
        {
            Config = config,
            Auth = auth,
            LlmClient = newLlmClient,
            Model = newModel,
            ToolRegistry = toolRegistry,
            SkillRegistry = skillRegistry,
            SummaryService = summaryService,
            McpRegistry = mcpRegistry,
            SessionId = session.SessionId,
            UserId = userId,
            ProjectId = project?.Id,
            ProjectName = project?.Name,
            ThinkingPreference = thinkingPreference,
            PermissionPolicy = permissionPolicy
        };
        _runtime.AttachDelegationTools(toolRegistry, agentOptions, auth, CreateChatSubagentChannel(permissionPolicy));
        var newAgent = await CreateAgentAsync(agentOptions, permissionPolicy);

        // 落盘切换（设计 §7）：overrides 固化基准（§6.5 旧会话）+ 新主模型；兼容字段由 UpdateModelOverridesAsync 同步。
        // thinking 同步落盘：显式参数写入（null 即 default，清除 override 回落全局默认），缺省保留原值。
        // 固化基准用 ToModelReference：统一前 chat 会话的 model 列是完整引用，直接用；统一后裸 id 拼接。
        var overrides = session.ModelOverrides
            ?? new InsightaAI.Agent.Models.ModelSelectionSet
            {
                Primary = { Model = CliConfig.ToModelReference(session.Model, session.Provider) }
            };
        overrides.Primary.Model = modelRef;
        if (parts.Length == 3)
            overrides.Primary.Thinking = requestedThinking;
        await session.UpdateModelOverridesAsync(overrides);

        _renderer.ShowSuccess(CliStrings.Format("ChatModelSwitchedFormat", newProviderName, newModel.ModelId));
        return newAgent;
    }

    private async Task HandleCompactCommandAsync(string input, Agent agent, ChatSession session)
    {
        var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var strategy = parts.Length > 1 ? parts[1] : "auto";

        // 构建上下文
        var context = new AgentContext
        {
            SessionId = session.SessionId,
            History = await session.GetLlmHistoryAsync()
        };

        // 资源自带样式标签（[yellow]⟳[/] 等），Show 家族会将其转义为字面文本——框架可信串走 ShowMarkup
        _renderer.ShowMarkup(CliStrings.Format("ChatCompactingFormat", strategy));

        try
        {
            var result = await agent.CompactContextAsync(strategy, context);

            if (result != null)
            {
                // 同步压缩后的消息到会话
                var compactedMessages = result.RequestMessages?.ToList() ?? [];
                await session.ReplaceMessagesAsync(compactedMessages);

                var tokenDelta = result.PreCompactTokens - result.PostCompactTokens;
                var msgDelta = result.PreCompactMessages - result.PostCompactMessages;
                _renderer.ShowMarkup(
                    CliStrings.Format("ChatCompactedFormat", result.StrategyName, result.PreCompactMessages, result.PostCompactMessages, msgDelta, result.PreCompactTokens, result.PostCompactTokens, tokenDelta));
            }
            else
            {
                _renderer.ShowMarkup(CliStrings.ChatNothingToCompact);
            }
        }
        catch (Exception ex)
        {
            // ex.Message 可能含 ']' 等 markup 元字符，插值前转义；[red] 外壳由资源串自带，走 ShowMarkup 渲染
            _renderer.ShowMarkup(CliStrings.Format("ChatCompactFailedFormat", Markup.Escape(ex.Message)));
        }
    }

    private async Task ExecuteAgentAsync(Agent agent, string userInput, AgentContext context)
    {
        using var eventRenderer = new EventRenderer();
        // Live 与阻塞式 prompt（审批/ask，含子代理透传）互斥持有终端：审批 UI 经
        // LiveDisplayGate 在渲染前暂停进度 Live、应答后恢复。每次 agent run 重注册；
        // 先 Reset 防跨 run 晚到的审批回调命中已 Dispose 的旧 renderer（reviewer #1）。
        LiveDisplayGate.Reset();
        LiveDisplayGate.Register(eventRenderer.PauseLiveAsync, eventRenderer.ResumeLiveAsync);
        using var cts = new CancellationTokenSource();

        // 启动 ESC 监听后台任务
        // 注意：不能把 cts.Token 传给 Task.Delay，否则取消时会抛异常导致任务异常退出
        var escListenerTask = Terminal.SupportsKeyAvailable
            ? Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    if (Console.KeyAvailable)
                    {
                        var key = Console.ReadKey(intercept: true);
                        if (key.Key == ConsoleKey.Escape)
                        {
                            cts.Cancel();
                            break;
                        }
                    }
                    await Task.Delay(50).ConfigureAwait(false);
                }
            })
            : Task.CompletedTask;

        try
        {
            // 消息持久化由 Agent 自动处理（经 ISessionManager）
            // 这里只负责渲染和展示
            await foreach (var agentEvent in agent.RunStreamAsync(userInput, context, cts.Token))
            {
                cts.Token.ThrowIfCancellationRequested();
                await eventRenderer.HandleEventAsync(agentEvent);
            }
        }
        catch (OperationCanceledException)
        {
            await eventRenderer.ShowInterruptedAsync();
        }
        catch (Exception ex)
        {
            _renderer.ShowError(ex.Message);
        }
        finally
        {
            cts.Cancel(); // 确保 ESC 监听任务退出
            try { await escListenerTask; } catch { }
        }
    }

    /// <summary>
    /// Tools requiring terminal confirmation before execution in interactive chat
    /// (Default policy). FullAccess skips this hook entirely — SecurityPolicyHook
    /// (deny_list) remains the unconditional floor. The default-allow tier and ask_user
    /// are exempt via ApprovalGateExemptions inside the hook itself (defense-in-depth).
    /// </summary>
    internal static readonly string[] TerminalApprovalTools =
        ["bash", "write_file", "read_file", "edit_file", "web_fetch", "capture_screen"];

    /// <summary>
    /// Create the agent and attach the terminal approval hook — chat-owned interaction
    /// concern (AgentFactory is channel-agnostic; RunApplication attaches its IPC hook
    /// the same way). BOTH agent construction sites (initial run + /model rebuild) must
    /// go through this helper: bypassing it silently drops approval gating after a
    /// model switch. Hook attachment happens after CreateAsync, so the factory-internal
    /// SeedAlwaysAllowedTools prefill precedes any approval hook — first tool call
    /// short-circuits on persisted permissions.
    /// </summary>
    internal async Task<Agent> CreateAgentAsync(AgentCreationOptions options, PermissionPolicy policy)
    {
        var agent = await _agentFactory.CreateAsync(options);
        if (policy == PermissionPolicy.Default)
        {
            agent.AddHook(new TerminalPermissionHook(TerminalApprovalTools));
        }

        return agent;
    }

    private ToolRegistry CreateToolRegistry(PermissionPolicy permissionPolicy)
    {
        var registry = _runtime.CreateHostToolPool();

        // ask_user 版本由策略派生（permission-policy-design.md §3 组合矩阵）：
        // Default = 终端交互提问；FullAccess = no-op（无人值守无阻塞等待点）。
        registry.Register(permissionPolicy == PermissionPolicy.FullAccess
            ? _runtime.CreateNoOpAskUser()
            : new AskUserTool((question, choices, multipleSelect) =>
                // 渲染收敛到 TerminalAskUi（D5=b）：与子代理透传共用同一 ask UI，
                // 父会话无 origin 前缀。全程异步——ask 内部要等 LiveDisplayGate 信号量，
                // 同步阻塞包装有死锁面（reviewer #2）。
                TerminalAskUi.AskAsync(question, choices, multipleSelect)));

        return registry;
    }

    /// <summary>
    /// chat 侧透传通道判据（subagent-approval-policy-design.md §3.1/D5=b，与 run 侧 §3.2 对称）：
    /// Default 策略下终端审批钩子在环 → Passthrough 时挂 TerminalSubagentChannel；
    /// FullAccess 无审批方（模型自由发挥语义）→ 不挂，adapter 降级 Silent + Warning。
    /// config subagent.approval 只能从基线收紧，Passthrough 且 Default 才生效。
    /// </summary>
    private TerminalSubagentChannel? CreateChatSubagentChannel(PermissionPolicy permissionPolicy) =>
        permissionPolicy == PermissionPolicy.Default
            && _config.Subagent.Approval == SubagentApprovalPolicy.Passthrough
                ? new TerminalSubagentChannel()
                : null;

    private async Task<ChatSession?> GetOrCreateSessionAsync(string? sessionId, bool continueLast,
        CliConfig config, string providerName, string userId, Func<string, bool> acquireSession)

    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            if (!acquireSession(sessionId))
                return null;
            var session = await ChatSession.LoadAsync(_sessionManager, sessionId);
            if (session == null)
            {
                _renderer.ShowError(CliStrings.Format("ChatSessionNotFoundFormat", sessionId));
                return null;
            }
            RestoreWorkDir(session.WorkDir);
            return session;
        }

        if (continueLast)
        {
            var workDir = Directory.GetCurrentDirectory();
            var record = await _sessionManager.GetLastSessionForWorkDirAsync(workDir);
            if (record == null)
            {
                _renderer.ShowError(CliStrings.Format("ChatNoHistoryForWorkDirFormat", workDir));
                return null;
            }
            if (!acquireSession(record.Id))
                return null;
            var session = await ChatSession.LoadAsync(_sessionManager, record.Id);
            if (session == null)
            {
                _renderer.ShowError(CliStrings.Format("ChatSessionCorruptedFormat", record.Id));
                return null;
            }
            RestoreWorkDir(session.WorkDir);
            _renderer.ShowInfo(CliStrings.Format("ChatSessionResumedFormat", session.SessionId));
            return session;
        }

        var workDir2 = Directory.GetCurrentDirectory();
        var project = await _projectStore.UpsertAsync(workDir2);
        // 与 RunApplication.GetSessionAsync 同构：直走 ISessionManager，user_id 随创建落库
        var created = await _sessionManager.CreateSessionAsync(
            CliConfig.ParseModelReference(config.PrimaryModel).ModelKey, // 裸 modelId：sessions.model 与 run 统一，provider 分列存 providerName

            providerName,
            userId: userId,
            workDir: workDir2,
            projectId: project.Id,
            modelOverrides: null); // overrides 只存偏离全局的状态：新会话不快照全局默认（设计 §6.2 v2）
        // Creation has already inserted the session in the index. If acquiring its
        // write lock fails, the empty session is left behind (#54).
        return acquireSession(created.Id) ? new ChatSession(_sessionManager, created) : null;

    }

    /// <summary>
    /// P5 记忆项目内化：宿主权威解析当前项目身份。resume 会话按 ProjectId 精确回查
    /// （项目被删则降级为 null，不误绑新项目）；新会话按 workDir Upsert（命中复用/未命中注册）。
    /// </summary>
    private async Task<ProjectRecord?> ResolveProjectAsync(ChatSession session)
    {
        if (session.ProjectId is { } pid)
            return await _projectStore.ResolveAsync(pid);

        var workDir = session.WorkDir ?? Directory.GetCurrentDirectory();
        return await _projectStore.UpsertAsync(workDir);
    }

    private void RestoreWorkDir(string? workDir)
    {
        if (!SessionWorkDir.TryRestore(workDir))
        {
            _renderer.ShowWarning(CliStrings.Format("ChatWorkDirMissingFormat", workDir ?? string.Empty));
        }
    }

    /// <summary>
    /// 启动校验（设计 §10「ChatApplication 启动校验」）：主模型必查；
    /// secondary/vision 配置了才校验（未配置运行时按解析链兜底 primary）。
    /// 校验统一走 EnsureModelUsable：含存在性、enabled 与 provider 检查，具体原因输出 stderr。
    /// </summary>
    private static bool ValidateConfig(CliConfig config, AuthConfig auth)
    {
        try
        {
            config.EnsureModelUsable(auth, config.PrimaryModel, "primary_model");
            if (!string.IsNullOrWhiteSpace(config.SecondaryModel))
                config.EnsureModelUsable(auth, config.SecondaryModel, "secondary_model");
            if (!string.IsNullOrWhiteSpace(config.VisionModel))
                config.EnsureModelUsable(auth, config.VisionModel, "vision_model");
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return false;
        }

        return true;
    }
}
