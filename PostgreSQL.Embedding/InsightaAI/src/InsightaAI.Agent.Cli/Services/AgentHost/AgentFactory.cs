using InsightaAI.Agent;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Hooks;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Context;
using InsightaAI.Agent.Context.Compaction;
using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Diagnostics;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Memory;
using InsightaAI.Agent.MetaLearning;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Mcp.Local;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Storage.Todos;
using InsightaAI.Agent.Storage.Usage;
using InsightaAI.Agent.Security;
using InsightaAI.Agent.Extensions;
using InsightaAI.Agent.Stop;
using InsightaAI.Agent.Vision;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Agent.Cli.Services.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;

namespace InsightaAI.Agent.Cli.Services.AgentHost;

/// <summary>
/// 负责创建和配置 CLI 使用的 Agent。
/// </summary>
public sealed class AgentFactory : IAgentFactory
{
    private readonly ISessionManager _sessionManager;
    private readonly ILoggerFactory _loggerFactory;
    private readonly InsightaAI.LLM.LlmClientFactory _llmClientFactory;
    private readonly ITokenUsageStore? _tokenUsageStore;

    public AgentFactory(
        ISessionManager sessionManager,
        ILoggerFactory loggerFactory,
        InsightaAI.LLM.LlmClientFactory llmClientFactory,
        ITokenUsageStore? tokenUsageStore = null)
    {
        ArgumentNullException.ThrowIfNull(sessionManager);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(llmClientFactory);
        _sessionManager = sessionManager;
        _loggerFactory = loggerFactory;
        _llmClientFactory = llmClientFactory;
        _tokenUsageStore = tokenUsageStore;
    }

    public async Task<Agent> CreateAsync(
        AgentCreationOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var userId = options.UserId ?? GetOrCreateUserId();
        var defaultAgentConfig = new AgentConfig
        {
            Id = "cli-agent",
            Name = "InsightaAI CLI",
            CustomInstructions = options.Config.CustomInstructions,
            Model = options.Model.ModelId,
            Provider = options.Model.ProviderId,
            MaxTokens = options.Model.MaxTokens,
            MaxToolRounds = options.Config.MaxToolRounds,
            UserId = userId,
            ProjectId = options.ProjectId,
            ProjectName = options.ProjectName,
            WorkingDirectory = Directory.GetCurrentDirectory(),
            DenyRules = CreateDenyRules(options.Config.Security),
            SensitivePaths = options.Config.Security.SensitivePaths,
            ParallelToolExecution = options.Config.ParallelToolExecution,
            ReasoningPreference = options.ThinkingPreference ?? ReasoningPreference.Default
        };
        // Output finalization pipeline is opt-in via environment variable.
        var environment = new CliEnvironment(options.Config.Envs);
        var agentConfig = options.AgentConfigOverride is { } profile
            ? ApplyProfile(profile, defaultAgentConfig, options)
            : defaultAgentConfig;

        // Subagents are non-interactive and have no UI rendering constraint, so they
        // always run tools in parallel regardless of the parent agent's setting or profile.
        if (!options.IsInteractiveSession)
        {
            agentConfig = agentConfig with { ParallelToolExecution = true };
        }

        // Interactive + Default = blocking terminal prompts in the tool loop (chat's
        // TerminalPermissionHook): parallel execution would race two SelectionPrompts, or a
        // Live progress region against a prompt, on one console (TODO #49). Serialize that
        // quadrant unconditionally — interactive correctness outranks the parallel
        // throughput preference. The other two quadrants keep the config value:
        // - !IsInteractiveSession: IPC approval is id-keyed and concurrency-safe, no terminal;
        // - interactive + FullAccess: no blocking prompts exist, user preference is honored.
        if (ShouldSerializeTools(options.IsInteractiveSession, options.PermissionPolicy))
        {
            agentConfig = agentConfig with { ParallelToolExecution = false };
        }

        // Capability switches (§3.1): translate switched-off groups into tool exclusions
        // appended AFTER profile/default merging — the single enforcement point for both
        // paths. UseProjectInstructions applies on the default path only; subagent profiles
        // keep their dedicated definition field (no double-write conflict).
        var capabilityExclusions = options.CapabilityOptions.ToExcludedToolNames();
        if (capabilityExclusions.Count > 0)
        {
            agentConfig = agentConfig with
            {
                ExcludedToolNames = agentConfig.ExcludedToolNames
                    .Concat(capabilityExclusions)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()
            };
        }
        if (!options.CapabilityOptions.UseProjectInstructions)
        {
            agentConfig = agentConfig with { IncludeProjectInstructions = false };
        }

        // Todo 注入策略（post-merge，两条装配路径的唯一 enforcement point）：判据是
        // main-ness（AgentConfigOverride is null）而非交互与否——与 ShouldAssembleStopCheck
        // 同轴。主代理始终注入清单本体（跨轮 prefix 稳定，Turn 内 cache 有利）；子代理/克隆
        // 按需注入（回显即权威态；子会话清单恒空，注入结果与 Always 一致）。注入策略是宿主
        // 装配决策，无条件覆写，不留给 profile 模板定制空间（模板只声明工具白名单）。
        agentConfig = agentConfig with
        {
            TodoInjection = new InsightaAI.Agent.Context.SystemPrompt.TodoContextInjectionOptions
            {
                Strategy = ResolveTodoInjectionStrategy(options.AgentConfigOverride)
            }
        };

        agentConfig = agentConfig with
        {
            EnableOutputContinuation = environment.Get("INSIGHTA_OUTPUT_CONTINUATION") == "1"
        };

        // Stop 判定开关（stop-decision-design.md）：config 偏好 || 环境变量
        // （INSIGHTA_STOP_CHECK=1 可临时开启，不需要改配置文件）。
        agentConfig = agentConfig with
        {
            EnableStopCheck = options.Config.EnableStopCheck || environment.Get("INSIGHTA_STOP_CHECK") == "1"
        };

        SessionMemoryHook? sessionMemoryHook = null;
        if (!string.IsNullOrEmpty(options.SessionId))
        {
            sessionMemoryHook = new SessionMemoryHook(
                options.SessionId,
                userId,
                options: new SessionMemoryOptions { EnableLlmSummary = true },
                summaryService: options.SummaryService,
                logger: _loggerFactory.CreateLogger<SessionMemoryHook>());
        }

        // 会话级权限存储：AllowAlways 决策持久化到会话目录，
        // chat resume 与 run 重启（含 IPC 审批）后免重新授权
        SessionToolPermissionStore? toolPermissionStore = null;
        if (!string.IsNullOrEmpty(options.SessionId))
        {
            toolPermissionStore = new SessionToolPermissionStore();
        }

        var contextManager = CreateContextManager(
            options.Model,
            options.SummaryService,
            sessionMemoryHook,
            options.ToolRegistry);

        // Memory storage is an Agent service. Tool exclusions constrain access without
        // removing the service from an isolated subagent's DI container.
        var memoryManager = CreateMemoryManager();
        // Capability switches empty out their registries (switched-off skills/mcp have no
        // providers to enumerate, so Layer 4 prompt injection stays empty too).
        var skillRegistry = options.CapabilityOptions.UseSkills
            ? options.SkillRegistry
            : new SkillRegistry();
        // OAuth 持久化：仅当「启用 MCP 且未注入 registry」时才创建默认 SQLite store。
        // 禁用 MCP / 注入 registry / 只读命令都不无谓打开 insighta.db 并写 WAL + 建表
        // （禁用路径直接换空 registry，默认 registry 在该象限根本不被消费）。
        McpRegistry effectiveMcpRegistry;
        if (options.CapabilityOptions.UseMcp)
        {
            var mcpRegistry = options.McpRegistry;
            if (mcpRegistry is null)
            {
                var oauthStore = McpOAuthStoreFactory.CreateDefault();
                // loggerFactory 让 OAuth 预注册回退原因可观察（mcp-oauth-auth-design.md §6.6），
                // 否则生产环境 fallback 静默，Atlassian 类问题事后难以诊断。
                mcpRegistry = new McpRegistry(new SimpleMcpConnectionPool(oauthStore, oauthStore, loggerFactory: _loggerFactory));
            }

            effectiveMcpRegistry = mcpRegistry;
        }
        else
        {
            effectiveMcpRegistry = new McpRegistry(new SimpleMcpConnectionPool());
        }
        var agent = new AgentBuilder(agentConfig)
            .WithLlm(options.LlmClient)
            .WithToolRegistry(options.ToolRegistry)
            .WithSkillRegistry(skillRegistry)
            .WithMcpRegistry(effectiveMcpRegistry)
            .WithContextManager(contextManager)
            .WithMemoryManager(memoryManager)
            .WithSessionManager(_sessionManager)
            .WithLoggerFactory(_loggerFactory!) // 构造函数 ThrowIfNull 保证非空
            .ConfigureServices(services =>
            {
                services.AddSingleton<IEnvironmentVariableReader>(environment);
                if (toolPermissionStore != null)
                {
                    services.AddSingleton<IToolPermissionStore>(toolPermissionStore);
                }
                // 会话 todo 清单存储（#35 路线 D+）：write_todo 写 todos.json，Layer 4 注入读同一文件。
                // 有会话上下文才注册；未注册时 TodoTool 显式报错（无会话即无清单语义）。
                if (!string.IsNullOrEmpty(options.SessionId))
                {
                    services.AddSingleton<ITodoStore>(new SessionTodoStore());
                }
                // Stop 判定管线装配（stop-decision-design.md §4.2/§4.5，Step 2 起）。档位 =
                // 交互轴 × 策略轴（ResolveStopCheckMode）：有终端在环（chat，含 FullAccess）→ Soft
                // ——人在场时"停下等输入"是正确行为，Hard 只属无人值守（§4.9 不做清单）；无终端
                // + Default（run IPC 宿主在环，能接住"等输入"）→ Soft；无终端 + FullAccess（裸 run）
                // → Hard（block 达上限才放行）。子代理/profile（AgentConfigOverride 非空）即便继承
                // 父策略也排除。管线未注册 = Agent 行为零变化。
                if (ShouldAssembleStopCheck(
                        agentConfig.EnableStopCheck, options.AgentConfigOverride, options.SessionId))
                {
                    services.AddSingleton(sp => new StopDecisionOptions
                    {
                        Mode = ResolveStopCheckMode(options.IsInteractiveSession, options.PermissionPolicy),
                        Policies = [new TodoStopPolicy(
                            sp.GetRequiredService<ITodoStore>(),
                            _loggerFactory.CreateLogger<TodoStopPolicy>())]
                    });
                }
                // 注册内置工具的容器服务（IFileSystem/IVisionService 等），供工具经 context.Services 解析
                services.AddBuiltInToolServices();
                // 覆盖 AgentBuilder 的默认注册：携带 security.redact_rules 自定义脱敏规则。
                // 后注册者胜出（Microsoft DI 语义），子代理经同一工厂创建故同样生效。
                services.AddSingleton<ISecretRedactor>(
                    SecretRedactionPipeline.CreateDefault(CreateRedactRules(options.Config.Security)));
                var visionModel = options.VisionModelOverride ?? options.Config.VisionModel;
                if (!string.IsNullOrWhiteSpace(visionModel))
                {
                    // 视觉模型显式配置后才注册；未注册时 read_image 工具报"未配置"，不静默降级到主模型
                    if (options.Config.Models.TryGetValue(visionModel, out var visionEntry)
                        && CliConfig.DeclaresMultimodal(visionEntry) == false)
                    {
                        // 显式声明了能力且不含 multimodal：警告不阻断（未声明视为未知，不提示）
                        var vlogger = _loggerFactory.CreateLogger<AgentFactory>();
                        vlogger.LogWarning(
                            "Vision model {VisionModel} does not declare 'multimodal' capability; image input may fail. Declared capabilities: [{Capabilities}].",
                            visionModel, string.Join(", ", visionEntry.Capabilities ?? []));
                    }

                    services.AddSingleton(new VisionOptions
                    {
                        Model = visionModel,
                        ClientFactory = modelRef => LlmClientFactory.Create(_llmClientFactory, options.Auth, options.Config, modelRef),
                        // 视觉调用记账（usage-statistics-design.md §3.3 v1.1）：per-CreateAsync 装配，
                        // 主/子代理各自实例天然带各自会话身份（source=vision）。
                        UsageStore = _tokenUsageStore,
                        SessionId = options.SessionId,
                        ProjectId = options.ProjectId
                    });
                }
                else if (CliConfig.DeclaresMultimodal(options.Model) == false)
                {
                    // 无视觉模型且主模型显式非 multimodal：拒绝 fallback 的原因透传给 read_image
                    // （模型管理设计 §3.5 / 验收 18），避免只报"未配置"丢失原因
                    services.AddSingleton(new VisionUnavailableReason("主模型不支持图像，请配置视觉模型。"));
                }
            })
            .Build();

        agent.AddHook(new SecurityPolicyHook(agentConfig.DenyRules, agentConfig.SensitivePaths));
        // Terminal approval gating is chat-owned (ChatApplication.CreateAgentAsync attaches
        // TerminalPermissionHook) and run-owned (RunApplication attaches IpcPermissionHook) —
        // the factory has zero knowledge of interaction channels. SecurityPolicyHook above
        // is unconditional; it is the safety floor for every channel and policy.

        // 会话恢复时预填持久化的授权列表；须在任何审批 hook 之前完成，
        // 首个工具调用即可短路。Load 失败不阻断 Agent 创建（回到逐次授权）。
        if (toolPermissionStore != null)
        {
            try
            {
                var seeded = await toolPermissionStore.LoadAlwaysAllowedToolsAsync(
                    options.SessionId!, cancellationToken);
                agent.SeedAlwaysAllowedTools(seeded);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // 读取失败视作无持久化授权，回到逐次审批
            }
        }

        var metaLearningStore = new MetaLearningStore();
        await metaLearningStore.EnsureInitializedAsync();
        agent.AddHook(new MetaLearningHook(metaLearningStore));

        if (sessionMemoryHook != null)
        {
            agent.AddAgentHook(sessionMemoryHook);
        }

        if (environment.Get("INSIGHTA_TELEMETRY") == "1")
        {
            agent.AddTelemetry(options.SessionId);
        }

        // token 用量采集：框架内 hook + store，CLI 宿主仅在此装配。
        // 模型标签使用已解析的 provider 和实际 modelId。
        if (_tokenUsageStore is not null && !string.IsNullOrWhiteSpace(options.SessionId))
        {
            var modelLabel = BuildModelLabel(agentConfig.Provider, agentConfig.Model);
            agent.AddAgentHook(new TokenUsageRecorderAgentHook(
                _tokenUsageStore,
                options.SessionId,
                options.ProjectId,
                modelLabel,
                _loggerFactory.CreateLogger<TokenUsageRecorderAgentHook>()));
        }

        return agent;
    }

    /// <summary>
    /// 用户感知的模型标签 "{provider}/{modelId}"；provider 缺失（手工构造的 ModelEntry /
    /// 旧调用方）时退化为裸 modelId。禁止按 ModelId 反查 provider（多厂商同 modelId 会张冠李戴）。
    /// </summary>
    public static string BuildModelLabel(string? provider, string model)
    {
        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model id must not be empty.", nameof(model));
        return string.IsNullOrWhiteSpace(provider) ? model : $"{provider}/{model}";
    }

    /// <summary>
    /// 工具执行串行化判据：交互会话 + Default 策略 = 工具循环里有阻塞式终端审批
    /// （chat 的 TerminalPermissionHook），并行执行会在单个 console 上竞态（两个
    /// SelectionPrompt 并发、或 Live 进度区域与 Prompt 抢终端，TODO #49）→ 串行。
    /// 其余象限不触碰配置值：非交互（run IPC id 键控并发安全）、交互 + FullAccess
    /// （无阻塞 Prompt）。抽为纯函数供装配判据矩阵测试锁定（判据内联测不出错的教训，
    /// 见 StopCheckAssemblyMatrixTests）。
    /// </summary>
    internal static bool ShouldSerializeTools(
        bool isInteractiveSession,
        PermissionPolicy permissionPolicy) =>
        isInteractiveSession && permissionPolicy == PermissionPolicy.Default;

    /// <summary>
    /// Todo 注入策略判据：main-ness（AgentConfigOverride is null）而非交互与否——
    /// 与 <see cref="ShouldAssembleStopCheck"/> 的"屏幕前有没有人"同轴。主代理 Always
    /// （跨轮 prefix 稳定）；子代理/克隆 OnDemand（回显即权威态）。
    /// </summary>
    internal static InsightaAI.Agent.Context.SystemPrompt.TodoInjectionStrategy ResolveTodoInjectionStrategy(
        AgentConfig? agentConfigOverride) =>
        agentConfigOverride is null
            ? InsightaAI.Agent.Context.SystemPrompt.TodoInjectionStrategy.Always
            : InsightaAI.Agent.Context.SystemPrompt.TodoInjectionStrategy.OnDemand;

    /// <summary>
    /// Stop 判定管线装配判据（stop-decision-design.md §4.5"屏幕前有没有人"的 CLI 代理指标）。
    /// 装配只看"有没有会话承载收束状态"——开关 + 非子代理 + 有会话；有人/无人与档位
    /// （Soft/Hard）由 <see cref="ResolveStopCheckMode"/> 按交互轴 × 策略轴决定。
    /// 抽为纯函数供装配判据矩阵测试锁定（pi review 盲区：判据内联时 chat 对、run 全错无人能测出）。
    /// </summary>
    internal static bool ShouldAssembleStopCheck(
        bool enableStopCheck,
        AgentConfig? agentConfigOverride,
        string? sessionId) =>
        enableStopCheck
        && agentConfigOverride is null
        && !string.IsNullOrEmpty(sessionId);

    /// <summary>
    /// Stop 判定档位（stop-decision-design.md §4.5）：交互轴决定 Soft/Hard，策略轴只在
    /// 非交互时细分。有终端在环（chat，无论策略——人在场时"停下等输入"是正确行为，
    /// §4.9 明确 chat 硬拦截不做）→ Soft；无终端 + Default（run IPC 宿主在环，可接住
    /// "等输入"）→ Soft；无终端 + FullAccess（裸 run，无人值守）→ Hard。
    /// </summary>
    internal static StopCheckMode ResolveStopCheckMode(
        bool isInteractiveSession,
        PermissionPolicy permissionPolicy) =>
        (isInteractiveSession, permissionPolicy) switch
        {
            (false, PermissionPolicy.FullAccess) => StopCheckMode.Hard,
            _ => StopCheckMode.Soft
        };

    private IMemoryManager CreateMemoryManager()
    {
        return new MemoryManager(
            new SqliteMemoryProvider(),
            _loggerFactory.CreateLogger<MemoryManager>());
    }

    private static IContextManager CreateContextManager(
        ModelEntry model,
        ISummaryService summaryService,
        SessionMemoryHook? sessionMemoryHook,
        ToolRegistry toolRegistry)
    {
        var contextWindowTokens = model.ContextWindow > 0
            ? model.ContextWindow.Value
            : ModelContextWindows.GetContextWindowSize(model.ModelId);

        var budget = new ContextBudget
        {
            MaxContextTokens = contextWindowTokens,
            ReservedForOutput = model.MaxTokens ?? 16_384,
            Enabled = true
        };

        var strategies = new List<ICompactStrategy>
        {
            new MicroCompactStrategy(toolRegistry)
        };

        if (sessionMemoryHook != null)
        {
            strategies.Add(new SessionMemoryCompactStrategy(sessionMemoryHook));
        }

        strategies.Add(new TraditionalCompactStrategy(summaryService));
        return new ContextManager(new CharTokenEstimator(), budget, strategies);
    }

    internal static string GetOrCreateUserId()
    {
        var configDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".insighta");
        Directory.CreateDirectory(configDir);

        var userIdFile = Path.Combine(configDir, "user_id");
        if (File.Exists(userIdFile))
        {
            return File.ReadAllText(userIdFile).Trim();
        }

        var userId = $"user_{Guid.NewGuid().ToString("N")[..12]}";
        File.WriteAllText(userIdFile, userId);
        return userId;
    }

    /// <summary>
    /// Validates and converts security.redact_rules (mirrors CreateDenyRules style: fail fast on
    /// invalid entries, never silently drop). Bounds follow the magpie evaluation: names feed
    /// placeholders, so they must stay token-shaped; regex length caps keep compilation cheap.
    /// </summary>
    private static IReadOnlyList<CustomRedactRule> CreateRedactRules(SecurityConfig security)
    {
        ArgumentNullException.ThrowIfNull(security);

        var entries = security.RedactRules;
        if (entries.Count == 0)
            return [];

        if (entries.Count > 32)
            throw new InvalidOperationException("security.redact_rules supports at most 32 entries.");

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPatterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return entries.Select(entry =>
        {
            if (string.IsNullOrWhiteSpace(entry.Name) ||
                !Regex.IsMatch(entry.Name, "\\A[A-Za-z][A-Za-z0-9_-]{0,31}\\z"))
            {
                throw new InvalidOperationException(
                    "security.redact_rules entries require a name starting with a letter, 1-32 chars total (letters, digits, '-' or '_').");
            }

            if (!seenNames.Add(entry.Name))
                throw new InvalidOperationException($"security.redact_rules name '{entry.Name}' is duplicated.");

            if (string.IsNullOrWhiteSpace(entry.Pattern))
                throw new InvalidOperationException("security.redact_rules entries require a non-empty pattern.");

            if (!seenPatterns.Add(entry.Pattern))
                throw new InvalidOperationException(
                    $"security.redact_rules pattern '{entry.Pattern[..Math.Min(24, entry.Pattern.Length)]}…' is duplicated.");

            if (!Enum.TryParse<CustomRedactMode>(entry.Mode, ignoreCase: true, out var mode))
                throw new InvalidOperationException(
                    $"Unsupported security.redact_rules mode '{entry.Mode}'. Use prefix or regex.");

            if (mode == CustomRedactMode.Prefix)
            {
                if (entry.Pattern.Length is < 3 or > 64)
                    throw new InvalidOperationException(
                        "security.redact_rules prefix patterns must be 3-64 chars.");
            }
            else
            {
                if (entry.Pattern.Length > 300)
                    throw new InvalidOperationException(
                        "security.redact_rules regex patterns must be at most 300 chars.");

                try
                {
                    _ = new Regex(entry.Pattern, RegexOptions.CultureInvariant);
                }
                catch (ArgumentException exception)
                {
                    throw new InvalidOperationException(
                        $"Invalid security.redact_rules regex '{entry.Pattern[..Math.Min(48, entry.Pattern.Length)]}…'.",
                        exception);
                }

                // Zero-length / empty-matching regexes would mask everywhere (magpie §1.2's
                // "matches nothing at all" failure mode): reject them up front.
                if (Regex.IsMatch(string.Empty, entry.Pattern, RegexOptions.CultureInvariant))
                    throw new InvalidOperationException(
                        "security.redact_rules regex must not match the empty string.");
            }

            return new CustomRedactRule(entry.Name, entry.Pattern, mode);
        }).ToArray();
    }

    private static IReadOnlyList<DenyRule> CreateDenyRules(SecurityConfig security)
    {
        ArgumentNullException.ThrowIfNull(security);

        return security.DenyList.Select(entry =>
        {
            if (string.IsNullOrWhiteSpace(entry.Pattern))
                throw new InvalidOperationException("security.deny_list entries require a non-empty pattern.");

            if (!Enum.TryParse<DenyMatchMode>(entry.Mode, ignoreCase: true, out var mode))
                throw new InvalidOperationException($"Unsupported security.deny_list mode '{entry.Mode}'. Use exact, glob, or regex.");

            if (mode == DenyMatchMode.Regex)
            {
                try
                {
                    _ = new Regex(entry.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                }
                catch (ArgumentException exception)
                {
                    throw new InvalidOperationException(
                        $"Invalid security.deny_list regex '{entry.Pattern}'.", exception);
                }
            }

            return new DenyRule(entry.Pattern, mode);
        }).ToArray();
    }

    private static AgentConfig ApplyProfile(
        AgentConfig profile,
        AgentConfig cliDefaults,
        AgentCreationOptions options)
    {
        if (!string.Equals(profile.Model, options.Model.ModelId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Invocation AgentConfig model '{profile.Model}' does not match resolved CLI model '{options.Model.ModelId}'.");
        }

        return profile with
        {
            MaxTokens = profile.MaxTokens is { } profileMaxTokens && cliDefaults.MaxTokens is { } cliMaxTokens
                ? Math.Min(profileMaxTokens, cliMaxTokens)
                : profile.MaxTokens ?? cliDefaults.MaxTokens,
            MaxToolRounds = Math.Min(profile.MaxToolRounds, cliDefaults.MaxToolRounds),
            Provider = cliDefaults.Provider,
            UserId = cliDefaults.UserId,
            WorkingDirectory = cliDefaults.WorkingDirectory,
            DenyRules = cliDefaults.DenyRules,
            SensitivePaths = cliDefaults.SensitivePaths,
            // 项目身份由宿主权威注入，子代理与 profile 一律继承（设计 §16.2）
            ProjectId = cliDefaults.ProjectId,
            ProjectName = cliDefaults.ProjectName
        };
    }
}
