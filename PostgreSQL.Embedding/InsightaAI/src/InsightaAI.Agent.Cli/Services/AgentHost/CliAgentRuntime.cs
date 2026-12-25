using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Extensions;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.Local;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Skills.Local;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Abstractions;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Cli.Services.Inbox;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Cli.Services.AgentHost;

/// <summary>
/// CLI Agent 运行时底座：chat / run 共用的装配内核
/// （docs/architecture/cli-runtime-foundation-design.md §3）。
/// 消除两个 Application 的抄写——委派装配、Skill/Mcp registry、SummaryService、
/// host 工具池各只有一份。交互设施（审批 hook、ask_user）按权限策略派生，
/// 本类只收敛无策略维度的装配。
/// </summary>
/// <remarks>
/// 依赖注入边界（设计 §3.0）：本类经 Program.cs 注册为 Scoped（跟随 Scoped
/// IAgentFactory）；测试路径可通过构造直接实例化。<paramref name="clientFactory"/>
/// 可选注入保留 RunProtocolTests 的 fake 客户端装配面。
/// </remarks>
public sealed class CliAgentRuntime
{
    private readonly CliConfig _config;
    private readonly ISessionManager _sessionManager;
    private readonly IAgentFactory _agentFactory;
    private readonly InsightaAI.LLM.LlmClientFactory _llmClientFactory;
    private readonly Func<AuthConfig, string?, ILlmClient>? _clientFactory;
    private readonly Microsoft.Extensions.Logging.ILoggerFactory? _loggerFactory;
    private readonly ILocalInbox? _inbox;
    private readonly InsightaAI.Agent.Storage.Usage.ITokenUsageStore? _usageStore;


    public CliAgentRuntime(
        CliConfig config,
        ISessionManager sessionManager,
        IAgentFactory agentFactory,
        InsightaAI.LLM.LlmClientFactory llmClientFactory,
        Func<AuthConfig, string?, ILlmClient>? clientFactory = null,
        Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory = null,
        ILocalInbox? inbox = null,
        InsightaAI.Agent.Storage.Usage.ITokenUsageStore? usageStore = null)

    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(sessionManager);
        ArgumentNullException.ThrowIfNull(agentFactory);
        ArgumentNullException.ThrowIfNull(llmClientFactory);
        _config = config;
        _sessionManager = sessionManager;
        _agentFactory = agentFactory;
        _llmClientFactory = llmClientFactory;
        _clientFactory = clientFactory;
        _loggerFactory = loggerFactory;
        _inbox = inbox;
        _usageStore = usageStore;

    }

    /// <summary>
    /// 全量工具池。**每次调用返回独立实例**（含独立的 FileReadState 等工具内状态）：
    /// 主 Agent 与子代理不共享工具实例；委派链为每次装配再取新池。
    /// 依据：子代理是独立会话与独立上下文，共享可变工具状态会引入隐式耦合
    /// （如 edit_file 读到另一会话留下的过期缓存）；独立池完全隔离、可推理，
    /// 代价仅为每次 12 个工具实例的构造，可忽略。
    /// </summary>
    public ToolRegistry CreateHostToolPool()
    {
        var registry = new ToolRegistry();
        if (_config.EnableBuiltInTools)
            registry.AddBuiltInTools(parallelToolExecution: _config.ParallelToolExecution);

        return registry;
    }

    /// <summary>
    /// 子代理正向投影（基座重构设计 §4，第三阶段）：
    /// <c>SubagentTools = toolNames ∩ hostPool − (DelegationToolNames.All + session_send)</c>。
    /// 委派族在投影层结构性消失——子代理 registry 不存在 delegate/delegate_batch，
    /// 深度限 1 由结构保证，不再依赖 ExcludedToolNames 黑名单同步。
    /// 池中缺失的工具按交集语义静默丢弃（descriptor 声明的 ask_user 由调用点按 D6
    /// 以 no-op 承接）；<paramref name="allowedToolNames"/> 只允许收窄，越界显式报错。
    /// CliInsightaSubagentAdapter 与 RunApplication profile 投影共用本函数。
    /// </summary>
    public static ToolRegistry CreateSubagentToolPool(
        string definitionId,
        IReadOnlyList<string>? toolNames,
        ToolRegistry hostPool,
        IReadOnlyList<string>? allowedToolNames = null)
    {
        // toolNames 可能为 null（subagent.json 反序列化缺省），按空白名单处理——
        // 与旧 adapter 防御语义一致（NullToolNames_TreatsItAsAnEmptyWhitelist）。
        var declared = toolNames ?? [];
        // session_send calls the main host's confirmation UI directly. A subagent must
        // not inherit that callback, even when an ad-hoc clone declares the whole pool.
        IEnumerable<string> permitted = declared.Except(
            [.. DelegationToolNames.All, SessionSendTool.ToolName], StringComparer.Ordinal);
        if (allowedToolNames is not null)
        {
            var allowed = allowedToolNames.Distinct(StringComparer.Ordinal).ToArray();
            var unknown = allowed.Except(declared, StringComparer.Ordinal).ToArray();
            if (unknown.Length > 0)
            {
                throw new InvalidOperationException(
                    $"--allowed-tools includes {string.Join(", ", unknown.Select(name => $"'{name}'"))}, " +
                    $"but subagent definition '{definitionId}' does not allow it.");
            }

            permitted = permitted.Where(allowed.Contains);
        }

        var registry = new ToolRegistry();
        foreach (var toolName in permitted.Distinct(StringComparer.Ordinal))
        {
            var tool = hostPool.GetExecutor(toolName);
            if (tool is not null)
                registry.Register(tool);
        }

        return registry;
    }

    /// <summary>
    /// No-op ask_user for unattended policies (FullAccess): the LLM gets an explicit
    /// "decide yourself" signal instead of a blocking wait or a missing-tool error
    /// (permission-policy-design.md §5.2 option A).
    /// </summary>
    public AskUserTool CreateNoOpAskUser() => new((_, _, _) => Task.FromResult(NoOpAskAnswer));

    /// <summary>Fixed answer returned by the no-op ask_user (LLM-facing, English by design).</summary>
    public const string NoOpAskAnswer =
        "Unattended environment: the user cannot be asked right now. Decide on your own with the information already available.";


    /// <summary>
    /// 委派链装配（chat / run 单份）：dispatcher + handler + 单一委派工具
    /// （DelegateTool，delegations 数组 1..10，即 <see cref="DelegationToolNames"/> 全族；
    /// 2026-11-19 由 delegate + delegate_batch 合并而来）。
    /// 子代理模板取独立新建的完整 host 池——静态预授权（descriptor 显式声明 toolNames
    /// 才授予）与主 Agent 的工具裁剪正交，实例隔离决策保持不变。
    /// adapter 是 runtime 级单例（基座设计 §3.0 单例化）：只持应用级服务，per-assembly
    /// 模板经 <see cref="SubagentInvocationContext.HostTemplate"/> 随请求传递。
    /// </summary>
    private CliInsightaSubagentAdapter? _insightaAdapter;
    private CliPiSubagentAdapter? _piAdapter;

    public void AttachDelegationTools(
        ToolRegistry target,
        AgentCreationOptions template,
        AuthConfig auth,
        ISubagentInteractionChannel? channel = null)
    {
        var delegationTemplate = template with
        {
            ToolRegistry = CreateHostToolPool(),
            UserId = template.UserId ?? AgentFactory.GetOrCreateUserId(),
            // 子代理 SummaryService 不带身份（usage-statistics-design.md §3.3）：主代理实例携带
            // 主会话 sessionId，子代理压缩若继承会错误归账到主会话——替换为无身份实例，
            // 服务侧 SessionId 空则防御跳过，子代理压缩暂不记账（已知限制）。
            SummaryService = CreateSummaryService(auth)
        };

        _insightaAdapter ??= new CliInsightaSubagentAdapter(_agentFactory, _sessionManager, _llmClientFactory);
        // pi adapter 同样无应用级以外的状态（options + storage），一并 runtime 级缓存
        _piAdapter ??= new CliPiSubagentAdapter(
            sessionManager: _sessionManager,
            logger: _loggerFactory?.CreateLogger<CliPiSubagentAdapter>());
        var dispatcher = new SubagentDispatcher([_insightaAdapter, _piAdapter]);
        var catalog = new LocalSubagentDefinitionStore();
        // channel 随模板传递（设计 §3.2）：Passthrough 时子代理审批/ask 经父通道透传；
        // null = 无通道，adapter 按设计 §7 降级 Silent + Warning。
        var handler = new CliSubagentDelegationHandler(
            catalog, dispatcher, delegationTemplate.UserId!, new CliHostTemplate(delegationTemplate, channel), _inbox);
        target.Register(new DelegateTool(
            handler,
            maxConcurrency: _config.Subagent.MaxConcurrency,
            maxDelegations: _config.Subagent.MaxDelegations));
    }

    /// <summary>
    /// Skill 注册表：就近原则——项目级 Skills 先注册，同名时项目生效、全局被遮蔽。
    /// </summary>
    public SkillRegistry CreateSkillRegistry()
    {
        var registry = new SkillRegistry();
        if (Directory.Exists(CliConfig.ProjectSkillsDir))
            registry.RegisterProvider(new LocalSkillProvider(CliConfig.ProjectSkillsDir));
        if (Directory.Exists(CliConfig.GlobalSkillsDir))
            registry.RegisterProvider(new LocalSkillProvider(CliConfig.GlobalSkillsDir));
        return registry;
    }

    /// <summary>
    /// MCP 注册表：全局 ~/.agents/mcp.json + 项目 .agents/mcp.json；两处均不存在时返回 null。
    /// </summary>
    public McpRegistry? CreateMcpRegistry()
    {
        var globalConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".agents",
            "mcp.json");
        var projectConfigPath = Path.Combine(Directory.GetCurrentDirectory(), ".agents", "mcp.json");
        if (!File.Exists(globalConfigPath) && !File.Exists(projectConfigPath))
            return null;

        var oauthStore = McpOAuthStoreFactory.CreateDefault();
        // loggerFactory 让 OAuth 预注册回退原因可观察（可空：无 logger 时 registrar 落 NullLogger）。
        var registry = new McpRegistry(new SimpleMcpConnectionPool(oauthStore, oauthStore, loggerFactory: _loggerFactory));
        if (File.Exists(globalConfigPath))
            registry.RegisterProvider(new JsonMcpServerProvider(globalConfigPath, "global"));
        if (File.Exists(projectConfigPath))
            registry.RegisterProvider(new JsonMcpServerProvider(projectConfigPath, "project"));
        return registry;
    }

    /// <summary>
    /// 摘要服务：模型解析链 modelReference &gt; secondaryModel &gt; 全局 secondary_model &gt; primary_model。
    /// clientFactory 默认走容器注入的 LlmClientFactory（共享 resilience HttpClient）；
    /// 构造函数注入的 clientFactory 覆盖保留测试装配面（RunProtocolTests fake 客户端）。
    /// 用量记账（usage-statistics-design.md §3.3 v1.1）：sessionId 非空时 SummaryService 带身份记账
    /// （source=summary）；缺省（子代理模板/测试装配）无身份 → 服务侧防御跳过，不记账。
    /// </summary>
    public ISummaryService CreateSummaryService(
        AuthConfig auth,
        string? modelReference = null,
        string? secondaryModel = null,
        string? sessionId = null,
        string? projectId = null)
    {
        // secondaryModel 覆盖 config secondary_model：校验后仍以模型引用（provider/model key）传递
        if (secondaryModel is not null && modelReference is null)
            _config.EnsureModelUsable(auth, secondaryModel, "--secondary-model");

        var model = modelReference ?? secondaryModel ?? _config.SecondaryModel ?? _config.PrimaryModel;
        var clientFactory = _clientFactory
            ?? ((credentials, reference) => reference is null
                ? LlmClientFactory.Create(_llmClientFactory, credentials, _config)
                : LlmClientFactory.Create(_llmClientFactory, credentials, _config, reference));
        return new SummaryService(new SummaryOptions
        {
            Model = model,
            ClientFactory = reference => clientFactory(auth, reference),
            UsageStore = _usageStore,
            SessionId = sessionId,
            ProjectId = projectId
        });
    }
}
