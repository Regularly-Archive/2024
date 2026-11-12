using InsightaAI.Agent;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Hooks;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.UI;
using InsightaAI.Agent.Context;
using InsightaAI.Agent.Context.Compaction;
using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Diagnostics;
using InsightaAI.Agent.Extensions;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.Local;
using InsightaAI.Agent.Memory;
using InsightaAI.Agent.MetaLearning;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Skills.Local;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Tools;
using InsightaAI.Agent.Tools.BuiltIn;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Services;

/// <summary>
/// Chat 应用服务 - 处理对话业务流程
/// </summary>
public sealed class ChatApplication : IChatApplication
{
    // 项目注册表（~/.insighta/projects.json）：新建会话时按归一化 workdir upsert 并记录 ProjectId
    private static readonly JsonProjectStore ProjectStore = new();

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

    private readonly IMessageStorage _storage;
    private readonly IAgentFactory _agentFactory;
    private readonly InsightaAI.LLM.LlmClientFactory _llmClientFactory;
    private readonly CliConfig _config;
    private readonly CliBootstrap _bootstrap;
    private readonly ChatRenderer _renderer = new();

    public ChatApplication(
        IMessageStorage storage,
        IAgentFactory agentFactory,
        InsightaAI.LLM.LlmClientFactory llmClientFactory,
        CliConfig config,
        CliBootstrap bootstrap)
    {
        _storage = storage;
        _agentFactory = agentFactory;
        _llmClientFactory = llmClientFactory;
        _config = config;
        _bootstrap = bootstrap;
    }

    /// <summary>
    /// 执行命令
    /// </summary>
    public async Task<int> ExecuteAsync(string? sessionId, bool continueLast = false, string? workDir = null)
    {
        var config = _config;
        var auth = AuthConfig.Load();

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

        // 创建工具注册表
        var toolRegistry = CreateToolRegistry();

        // 创建 SkillRegistry
        var skillRegistry = CreateSkillRegistry();
        var availableSkills = await skillRegistry.ListAllSkillsAsync();

        // 创建 McpRegistry
        var mcpRegistry = CreateMcpRegistry();

        // 获取或创建会话（先获取 sessionId）
        var session = await GetOrCreateSessionAsync(sessionId, continueLast, config, globalProvider);
        if (session == null) return 1;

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

        var summaryService = CreateSummaryService(config, auth, _llmClientFactory);
        var userId = AgentFactory.GetOrCreateUserId();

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
            ThinkingPreference = primaryThinking
        };
        RegisterDelegationTool(toolRegistry, agentOptions);
        var agent = await _agentFactory.CreateAsync(agentOptions);

        // 显示欢迎信息（thinking 归一化为小写档位，null = 模型默认 → default）
        _renderer.ShowWelcome(providerName, model.ModelId, primaryThinking?.ToString().ToLowerInvariant() ?? "default", session.SessionId, toolRegistry.GetDefinitions().Length, availableSkills.Count);
        _renderer.ShowHistory(session.Messages);

        // 运行对话循环
        await RunChatLoopAsync(session, agent, summaryService, config, auth, toolRegistry, skillRegistry, mcpRegistry, userId);

        _renderer.ShowInfo(CliStrings.Format("ChatSessionSavedFormat", session.SessionId));
        _renderer.ShowInfo(CliStrings.Format("ChatSessionResumeHintFormat", session.SessionId));
        _renderer.ShowInfo(CliStrings.ChatGoodbye);
        return 0;
    }

    /// <inheritdoc />
    public Task<int> RunAsync(string? sessionId, bool continueLast = false, string? workDir = null)
    {
        return ExecuteAsync(sessionId, continueLast, workDir);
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

    private async Task RunChatLoopAsync(ChatSession session, Agent agent, ISummaryService summaryService, CliConfig config, AuthConfig auth, ToolRegistry toolRegistry, SkillRegistry skillRegistry, McpRegistry? mcpRegistry, string userId)
    {
        var currentAgent = agent;

        while (true)
        {
            // 清空控制台输入缓冲区，防止 agent 执行期间残留的按键（如 ESC）泄漏到 prompt
            while (Terminal.SupportsKeyAvailable && Console.KeyAvailable)
            {
                Console.ReadKey(intercept: true);
            }

            var userInput = _renderer.PromptUser(SlashCommands);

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
                currentAgent = await HandleModelSwitchAsync(userInput, currentAgent, config, auth, session, summaryService, toolRegistry, skillRegistry, mcpRegistry, userId);
                continue;
            }

            // Title generation is auxiliary work. It must not delay the next user prompt
            // after the main agent response has already completed.
            _ = session.GenerateTitleIfNeededAsync(summaryService, userInput);

            // 构建上下文（用户消息由 Agent 自动持久化）
            var context = new AgentContext
            {
                SessionId = session.SessionId,
                History = await session.GetLlmHistoryAsync()
            };

            // 执行 Agent（消息持久化由 Agent 通过 IMessageStorage 自动处理）
            await ExecuteAgentAsync(currentAgent, userInput, context);
        }
    }

    /// <summary>
    /// 处理 /model 命令 - 会话内切换模型
    /// </summary>
    private async Task<Agent> HandleModelSwitchAsync(string input, Agent currentAgent, CliConfig config, AuthConfig auth, ChatSession session, ISummaryService summaryService, ToolRegistry toolRegistry, SkillRegistry skillRegistry, McpRegistry? mcpRegistry, string userId)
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

        // 释放旧 agent
        currentAgent.Dispose();

        // thinking 优先级：显式参数（null 值代表显式 default）> 缺省则沿用会话 override 链。
        var thinkingPreference = parts.Length == 3
            ? requestedThinking
            : ResolveChatThinking(session, config);

        // 用新模型重建 Agent（thinking 与启动/resume 同链：会话 override → 全局 model_defaults；
        // 非 default 档位必须随切换覆盖，否则新模型应用不到当前推理强度）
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
            ThinkingPreference = thinkingPreference
        };
        RegisterDelegationTool(toolRegistry, agentOptions);
        var newAgent = await _agentFactory.CreateAsync(agentOptions);

        // 落盘切换（设计 §7）：overrides 固化基准（§6.5 旧会话）+ 新主模型；兼容字段由 UpdateModelOverridesAsync 同步。
        // thinking 同步落盘：显式参数写入（null 即 default，清除 override 回落全局默认），缺省保留原值。
        var overrides = session.ModelOverrides
            ?? new InsightaAI.Agent.Models.ModelSelectionSet { Primary = { Model = $"{session.Provider}/{session.Model}" } };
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
            // 消息持久化由 Agent 自动处理（通过 IMessageStorage）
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

    private ToolRegistry CreateToolRegistry()
    {
        var registry = new ToolRegistry();
        registry.AddBuiltInTools(parallelToolExecution: _config.ParallelToolExecution);

        // 注册 ask_user 工具
        registry.Register(new AskUserTool(async (question, choices, multipleSelect) =>
        {
            return PromptForUserAnswer(question, choices, multipleSelect);
        }));

        return registry;
    }

    private static string PromptForUserAnswer(string question, string[]? choices, bool multipleSelect)
    {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine(CliStrings.Format("ChatAskUserPromptFormat", Markup.Escape(question)));
            AnsiConsole.WriteLine();

            // 如果没有提供选项，默认使用 Yes/No
            var options = choices is { Length: > 0 } ? choices : [CliStrings.ChatAskUserYes, CliStrings.ChatAskUserNo];


            if (multipleSelect)
            {
                // 多选模式
                var selected = AnsiConsole.Prompt(
                    new MultiSelectionPrompt<string>()
                        .Title($"  {CliStrings.ChatAskUserMultiSelectTitle}")
                        .UseConverter(option => $"  {option}")
                        .NotRequired()
                        .AddChoices(options));

                return selected.Count > 0 ? string.Join(", ", selected) : CliStrings.ChatAskUserNoSelection;
            }
            else
            {
                // 单选模式
                var selected = AnsiConsole.Prompt(
                    new SelectionPrompt<string>()
                        .Title($"  {CliStrings.ChatAskUserSelectTitle}")
                        .UseConverter(option => $"  {option}")
                        .AddChoices(options));

                return selected;
            }
    }

    private void RegisterDelegationTool(ToolRegistry toolRegistry, AgentCreationOptions template)
    {
        var adapter = new CliInsightaSubagentAdapter(_agentFactory, _storage, _llmClientFactory, template);
        var piAdapter = new CliPiSubagentAdapter(storage: _storage);
        var dispatcher = new SubagentDispatcher([adapter, piAdapter]);
        var catalog = new LocalSubagentDefinitionStore();
        var handler = new CliSubagentDelegationHandler(catalog, dispatcher, template.UserId!);
        toolRegistry.Register(new DelegateTool(handler));
        toolRegistry.Register(new BatchDelegateTool(handler));
    }

    private static ISummaryService CreateSummaryService(
        CliConfig config,
        AuthConfig auth,
        InsightaAI.LLM.LlmClientFactory llmClientFactory)
    {
        Func<string, ILlmClient> clientFactory = modelRef => LlmClientFactory.Create(llmClientFactory, auth, config, modelRef);
        return new SummaryService(new SummaryOptions
        {
            Model = config.SecondaryModel ?? config.PrimaryModel,
            ClientFactory = clientFactory
        });
    }

    private static SkillRegistry CreateSkillRegistry()
    {
        var registry = new SkillRegistry();

        // 就近原则：项目级 Skills 先注册，同名时项目生效、全局被遮蔽
        if (Directory.Exists(CliConfig.ProjectSkillsDir))
        {
            registry.RegisterProvider(new LocalSkillProvider(CliConfig.ProjectSkillsDir));
        }

        // 全局 Skills 后注册
        if (Directory.Exists(CliConfig.GlobalSkillsDir))
        {
            registry.RegisterProvider(new LocalSkillProvider(CliConfig.GlobalSkillsDir));
        }

        return registry;
    }

    private async Task<ChatSession?> GetOrCreateSessionAsync(string? sessionId, bool continueLast, CliConfig config, string providerName)
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            var session = await ChatSession.LoadAsync(_storage, sessionId);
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
            var record = await _storage.GetLastSessionForWorkDirAsync(workDir);
            if (record == null)
            {
                _renderer.ShowError(CliStrings.Format("ChatNoHistoryForWorkDirFormat", workDir));
                return null;
            }
            var session = await ChatSession.LoadAsync(_storage, record.Id);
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
        var project = await ProjectStore.UpsertAsync(workDir2);
        return await ChatSession.CreateAsync(
            _storage,
            config.PrimaryModel,
            providerName,
            workDir2,
            project.Id,
            modelOverrides: null); // overrides 只存偏离全局的状态：新会话不快照全局默认（设计 §6.2 v2）
    }

    private void RestoreWorkDir(string? workDir)
    {
        if (!SessionWorkDir.TryRestore(workDir))
        {
            _renderer.ShowWarning(CliStrings.Format("ChatWorkDirMissingFormat", workDir ?? string.Empty));
        }
    }

    private static McpRegistry? CreateMcpRegistry()
    {
        var globalConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".agents",
            "mcp.json");
        var projectConfigPath = Path.Combine(
            Directory.GetCurrentDirectory(),
            ".agents",
            "mcp.json");

        var globalExists = File.Exists(globalConfigPath);
        var projectExists = File.Exists(projectConfigPath);

        if (!globalExists && !projectExists)
        {
            return null;
        }

        var pool = new SimpleMcpConnectionPool();
        var registry = new McpRegistry(pool);

        if (globalExists)
        {
            registry.RegisterProvider(new JsonMcpServerProvider(globalConfigPath));
        }

        if (projectExists)
        {
            registry.RegisterProvider(new JsonMcpServerProvider(projectConfigPath));
        }

        return registry;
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
