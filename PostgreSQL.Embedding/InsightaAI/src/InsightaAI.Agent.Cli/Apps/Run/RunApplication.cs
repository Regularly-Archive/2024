using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Hooks;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.Agent.Cli.Services.Sessions;
using InsightaAI.Agent.Cli.Services.Inbox;
using InsightaAI.Agent.Context;
using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Diagnostics;
using InsightaAI.Agent.Extensions;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.Local;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Skills;


using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.Logging;
using System.Text;

namespace InsightaAI.Agent.Cli.Apps.Run;

/// <summary>
/// Executes one non-interactive Agent turn while preserving the real Agent runtime and the
/// existing <see cref="AgentEvent"/> stream. The JSONL writer is only a transport boundary.
/// </summary>
public sealed class RunApplication
{
    private static readonly string[] TodoToolNames = InsightaAI.Agent.Tools.BuiltIn.TodoToolNames.All.ToArray();
    // skills/mcp/memory 分组名单已迁移：AgentCapabilityOptions.ToExcludedToolNames（能力开关转译）。
    // run 工具集恒为全量 host 池（通道/策略收束设计 D3）：收窄由 profile / capability 表达，无裁剪名单。

    private readonly ISessionManager _sessionManager;
    private readonly IProjectStore _projectStore;
    private readonly IAgentFactory _agentFactory;
    private readonly InsightaAI.LLM.LlmClientFactory _llmClientFactory;
    private readonly CliConfig _config;
    private readonly AuthConfig _auth;
    private readonly Func<AuthConfig, string?, ILlmClient> _clientFactory;
    private readonly Func<string, CancellationToken, ValueTask<SubagentDefinition?>> _profileResolver;
    private readonly CliAgentRuntime _runtime;
    private readonly ILocalInbox? _inbox;

    public RunApplication(
        ISessionManager sessionManager,
        IProjectStore projectStore,
        IAgentFactory agentFactory,
        InsightaAI.LLM.LlmClientFactory llmClientFactory,
        CliConfig config,
        AuthConfig? auth = null,
        Func<AuthConfig, string?, ILlmClient>? clientFactory = null,
        Func<string, CancellationToken, ValueTask<SubagentDefinition?>>? profileResolver = null,
        Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory = null,
        ILocalInbox? inbox = null,
        InsightaAI.Agent.Storage.Usage.ITokenUsageStore? usageStore = null)

    {
        ArgumentNullException.ThrowIfNull(sessionManager);
        ArgumentNullException.ThrowIfNull(projectStore);
        ArgumentNullException.ThrowIfNull(agentFactory);
        ArgumentNullException.ThrowIfNull(llmClientFactory);
        ArgumentNullException.ThrowIfNull(config);
        _sessionManager = sessionManager;
        _projectStore = projectStore;
        _agentFactory = agentFactory;
        _llmClientFactory = llmClientFactory;
        _config = config;
        _auth = auth ?? AuthConfig.Load();
        _clientFactory = clientFactory ?? ((credentials, modelReference) => modelReference is null
            ? Services.AgentHost.LlmClientFactory.Create(llmClientFactory, credentials, _config)
            : Services.AgentHost.LlmClientFactory.Create(llmClientFactory, credentials, _config, modelReference));
        _profileResolver = profileResolver ?? ((profileId, cancellationToken) =>
            new LocalSubagentDefinitionStore().FindAsync(profileId, cancellationToken));
        // 装配底座（chat/run 共用，设计 §3）：clientFactory 覆盖透传，保留测试 fake 客户端装配面
        _inbox = inbox;
        _runtime = new CliAgentRuntime(_config, _sessionManager, _agentFactory, llmClientFactory, clientFactory, loggerFactory, _inbox, usageStore);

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
        IInboxSessionLock? sessionLock = null;

        // Run-level cancellation combines three sources (#51): the caller's token, stdout
        // transport loss (host death → broken pipe), and stdin EOF (the approval host went
        // away). One CTS drives the agent loop, the IPC waits, and the event pump alike.
        // Disposed at `using` scope end (after this method's finally); the background stdin
        // reader outlives dispose on normal shutdown, so it must treat the CTS as
        // disposable at any moment (see StartPermissionResponseReaderAsync).
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // TryCancel, not the bare runCts.Cancel method group (claude code review #1): the
        // event fires synchronously inside WriteAsync's catch, and a dispose-race ODE
        // from the bare subscription would replace the original IOException — the exact
        // hazard TryCancel exists to prevent.
        writer.HostLost += () => TryCancel(runCts);
        var runToken = runCts.Token;

        try
        {
            ValidateRequest(request);
            ValidateConfig();
            ApplyWorkDir(request);
            cancellationToken.ThrowIfCancellationRequested();

            AgentCreationOptions options;
            ChatSession session;
            // Permission policy (permission-policy-design.md): session/task-scoped, explicit
            // --permission-policy only — deliberately NOT a config.json key (the risk-yourself
            // semantics of full_access demand a visible per-run decision). Omitted → Default;
            // a profile omits to FullAccess (statically pre-authorized, design §2 matrix).
            var hasProfile = !string.IsNullOrWhiteSpace(request.ProfileId);
            var resolvedPolicy = request.PermissionPolicy ?? (hasProfile
                ? PermissionPolicy.FullAccess
                : PermissionPolicy.Default);

            // D4: without an approval host on stdin a Default run would park every tool call
            // for up to IpcPermissionTimeout before failing closed — fail fast at startup
            // instead. An explicit stdin reader (tests) or redirected console input (a real
            // host spawn) counts as a host; the channel itself is always Stdio for run.
            if (LacksApprovalHost(resolvedPolicy, stdin is not null || Console.IsInputRedirected))
                throw new InvalidOperationException(
                    "No approval host is attached on standard input, so the default permission policy cannot ask for approvals. " +
                    "Use --permission-policy full-access or --profile for unattended runs.");
            if (_inbox != null && InboxEnvelope.IsKernelId(request.SessionId))
                sessionLock = _inbox.AcquireSession(request.SessionId!);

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
                if (_inbox != null && InboxEnvelope.IsKernelId(sessionId))
                {
                    sessionLock ??= _inbox.AcquireSession(sessionId);
                    // 与普通 resume 分支对齐：profile 会话 resume 同样真注入 pending handoff。
                    await _inbox.ReceiveAsync(sessionId, runToken);
                }
                options = options with { SessionId = session.SessionId };
            }
            else
            {
                // run 恒为 Stdio 通道（设计 D1）：工具集恒取全量 host 池，
                // ask_user 形态按策略二选一（D6：Default 真 IPC ask / FullAccess no-op）。
                var toolRegistry = _runtime.CreateHostToolPool();
                if (resolvedPolicy == PermissionPolicy.Default)
                {
                    ipcAsk = new IpcAskChannel(writer, IpcPermissionTimeout);
                    // 审批钩子提前创建（subagent-approval-policy-design.md §3.3）：
                    // AttachDelegationTools 需要完整的通道实体（hook + ask）构造
                    // IpcSubagentChannel；agent.AddHook 仍在 Agent 创建后执行。
                    // 三者都持有 runToken（#51）：宿主死亡/取消时挂起的审批与 ask 立即收束。
                    ipcHook = new IpcPermissionHook(writer, IpcPermissionTimeout);
                    toolRegistry.Register(new AskUserTool(
                        (question, choices, multipleSelect) =>
                            ipcAsk.AskAsync(question, choices, multipleSelect, runToken: runToken)));
                }
                else
                {
                    // FullAccess: no blocking wait-points — no-op ask keeps the tool
                    // callable so the model gets an explicit signal instead of an error.
                    toolRegistry.Register(_runtime.CreateNoOpAskUser());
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

                if (_inbox != null && InboxEnvelope.IsKernelId(sessionId))
                {
                    sessionLock ??= _inbox.AcquireSession(sessionId);
                    if (!string.IsNullOrWhiteSpace(request.SessionId))
                        await _inbox.ReceiveAsync(sessionId, runToken);
                    // Same registration rule as chat: sending approval goes through
                    // the permission gate (IpcPermissionHook in IPC mode), not the ask channel.
                    toolRegistry.Register(new SessionSendTool(_inbox));
                }

                // 已存在会话时，显式 --model / --thinking 与记录不一致则以参数更新（含顶层兼容字段同步）；
                // 未带参数的一侧保持会话记录不动。--thinking default 持久化为清除 override（评审 M2）。
                // effectivePrimary 走 ToModelReference：legacy 行（model 列含 '/'）原样用，
                // 避免裸拼接的 key 与 --model 参数假性不等而误判 modelChanged 多写一次 overrides（pi review M2）。
                var overrides = session.ModelOverrides;
                var effectivePrimary = overrides?.Primary.Model
                    ?? CliConfig.ToModelReference(session.Model, session.Provider);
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
                // P5 记忆项目内化：宿主权威解析项目身份（会话归属优先，缺失按 workDir upsert）
                var project = await ResolveProjectAsync(session).ConfigureAwait(false);
                if (project != null) await _projectStore.TouchAsync(project.Id).ConfigureAwait(false);
                options = new AgentCreationOptions
                {
                    Config = _config,
                    Auth = _auth,
                    LlmClient = client,
                    Model = primaryEntry,
                    ToolRegistry = toolRegistry,
                    SkillRegistry = _runtime.CreateSkillRegistry(),
                    // 摘要服务带会话身份（usage-statistics-design.md §3.3 v1.1）：标题生成与压缩摘要记账 source=summary
                    SummaryService = _runtime.CreateSummaryService(_auth, modelReference: secondaryRef,
                        sessionId: session.SessionId, projectId: project?.Id),
                    McpRegistry = _runtime.CreateMcpRegistry(),
                    IsInteractiveSession = false,
                    ThinkingPreference = primaryThinking,
                    VisionModelOverride = visionRef,
                    SessionId = session.SessionId,
                    ProjectId = project?.Id,
                    ProjectName = project?.Name,
                    PermissionPolicy = resolvedPolicy
                };

                // Passthrough 通道（设计 §3.2/§3.3）：Default 时 hook+ask 齐备，子代理审批/ask
                // 经父通道透传；FullAccess 无通道 → adapter 降级 Silent + Warning（§7）。
                _runtime.AttachDelegationTools(toolRegistry, options, _auth,
                    ipcHook is not null && ipcAsk is not null
                        ? new IpcSubagentChannel(ipcHook, ipcAsk, runToken)
                        : null);
            }

            // The host (desktop) refreshes its session list as soon as the run completes, so
            // unlike chat's fire-and-forget the title must exist before the main turn starts:
            // run.started already carries the fresh title and the list never shows a fallback.
            await GenerateTitleBeforeRunAsync(session, options.SummaryService, request.Input, cancellationToken)
                .ConfigureAwait(false);

            agent = await _agentFactory.CreateAsync(options, cancellationToken).ConfigureAwait(false);

            // FullAccess removes every approval layer except deny_list. An empty deny_list
            // therefore means zero safety lines — warn on stderr (JSONL stdout stays clean).
            // Profiles are exempt: their safety comes from the descriptor tool whitelist,
            // not deny_list (design §2 "profiles are pre-authorized").
            if (!hasProfile && resolvedPolicy == PermissionPolicy.FullAccess && options.Config.Security.DenyList.Count == 0)
            {
                Console.Error.WriteLine(
                    "Warning: permission policy is full-access and security.deny_list is empty — no safety rules are active for this run.");
            }

            if (resolvedPolicy == PermissionPolicy.Default)
            {
                // FullAccess skips the approval hook entirely (permission-policy-design.md §5.6):
                // tools execute directly, only SecurityPolicyHook (deny_list) remains.
                // ipcHook 已在 Default 分支提前创建（通道装配需要，设计 §3.3）。
                agent.AddHook(ipcHook!);
                // Console.In.ReadLineAsync() is sync-under-the-covers (SyncTextReader →
                // Kernel32.ReadFile); awaiting it inline would pin the whole ExecuteAsync
                // continuation chain on a blocking stdin read. Park the reader on the
                // thread pool so ExecuteAsync can proceed to RunStartedAsync.
                // stdin 编码必须显式 UTF-8：Console.In 跟随 Console.InputEncoding，
                // Windows 中文系统默认 CP936/GBK，会把宿主写来的 UTF-8 帧解码成乱码。
                // 不设全局 InputEncoding，避免波及交互模式（WindowsVtPromptInputSource）。
                _ = Task.Run(() => StartPermissionResponseReaderAsync(
                    stdin ?? new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: false),
                    ipcHook!, ipcAsk!, runCts));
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

            await foreach (var agentEvent in agent.RunStreamAsync(request.Input, context, runToken)
                .ConfigureAwait(false))
            {
                await writer.AgentEventAsync(agentEvent, runToken).ConfigureAwait(false);
                if (agentEvent is AgentTurnEndEvent ended)
                    result = ended.Result;
            }

            var exitCode = result?.Status == AgentStatus.Completed
                ? ExitCodes.Success
                : result?.Status == AgentStatus.Aborted
                    ? ExitCodes.Cancelled
                    : ExitCodes.Failed;

            await writer.RunCompletedAsync(sessionId, result, exitCode, runToken).ConfigureAwait(false);
            return new RunExecutionResult
            {
                ExitCode = exitCode,
                SessionId = sessionId,
                Status = result?.Status
            };
        }
        catch (OperationCanceledException)
        {
            // Best-effort completion frame: on HostLost the pipe is already broken, and a
            // throwing write here would mask the cancellation path itself (#51).
            try
            {
                await writer.RunCompletedAsync(sessionId, result, ExitCodes.Cancelled, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception completionFailure) when (completionFailure is IOException or ObjectDisposedException)
            {
                // Transport gone; exit code still reports Cancelled to whoever might see it.
            }
            return new RunExecutionResult
            {
                ExitCode = ExitCodes.Cancelled,
                SessionId = sessionId,
                Status = result?.Status ?? AgentStatus.Aborted
            };
        }
        catch (Exception exception) when (exception is IOException && runToken.IsCancellationRequested)
        {
            // Broken pipe on a transport write (pi review M1): HostLost raised synchronously
            // before the rethrow guarantees the run token is cancelled when we land here —
            // this is host death, not an ordinary IO failure. Share the OCE exit contract
            // (130 + run.cancelled) so both host-death modes are observably identical.
            try
            {
                await writer.RunCompletedAsync(sessionId, result, ExitCodes.Cancelled, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception completionFailure) when (completionFailure is IOException or ObjectDisposedException)
            {
                // The completion frame cannot reach the dead host either; exit 130 stands.
            }
            return new RunExecutionResult
            {
                ExitCode = ExitCodes.Cancelled,
                SessionId = sessionId,
                Status = result?.Status ?? AgentStatus.Aborted
            };
        }
        catch (Exception exception)
        {
            // Same best-effort rule: transport may already be dead when we report failure.
            try
            {
                await writer.RunFailedAsync(sessionId, exception.Message, ExitCodes.Failed, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception writeFailure) when (writeFailure is IOException or ObjectDisposedException)
            {
                // Transport gone; exit code still reports Failed to whoever might see it.
            }
            return new RunExecutionResult
            {
                ExitCode = ExitCodes.Failed,
                SessionId = sessionId
            };
        }
        finally
        {
            // token 用量 hook 为 fire-and-forget（Agent.cs），单发 run 进程退出前统一 drain，
            // 否则末轮写入与进程退出竞态会丢行（usage-statistics-design.md §5.2 M2）。
            if (agent is not null)
                await agent.FlushAgentEventHooksAsync().ConfigureAwait(false);
            using var releaseSession = sessionLock;

            ipcHook?.CancelAll();
            ipcAsk?.CancelAll();
            agent?.Dispose();
            client?.Dispose();
        }
    }

    /// <summary>Max time a tool call may stay suspended waiting for a host decision.</summary>
    private static readonly TimeSpan IpcPermissionTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Cancel without racing the `using` dispose (pi review M2): the background stdin
    /// reader can outlive <see cref="RunExecution"/> on normal shutdown, and Cancel() on
    /// a disposed CTS throws ObjectDisposedException. Dispose-after-cancel is a no-op,
    /// so swallowing ODE loses nothing.
    /// </summary>
    private static void TryCancel(CancellationTokenSource runCts)
    {
        try
        {
            runCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed: the run is over either way.
        }
    }

    /// <summary>
    /// D4（设计 §3）：Default 策略的 run 在 stdin 上没有审批宿主时返回 true——
    /// 此时每次挂起的工具调用要等满超时才 fail-closed，应启动即快速失败。
    /// <paramref name="stdinHostAttached"/> 覆盖显式传入的 stdin reader（测试）
    /// 与被重定向的控制台输入（真实宿主 spawn 的管道）。
    /// </summary>
    public static bool LacksApprovalHost(PermissionPolicy policy, bool stdinHostAttached) =>
        policy == PermissionPolicy.Default && !stdinHostAttached;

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
        CancellationTokenSource runCts)
    {
        // Token snapshot before the loop (pi review M2): ExecuteAsync disposes runCts via
        // `using` on normal completion while this reader is still parked in ReadLineAsync;
        // touching runCts.Token or Cancel() after dispose throws ObjectDisposedException.
        var runToken = runCts.Token;
        try
        {
            while (await stdin.ReadLineAsync(runToken).ConfigureAwait(false) is { } line)
            {
                // One line, one owner: try approval decisions first, then user answers.
                if (!hook.TryCompleteLine(line))
                    askChannel.TryCompleteLine(line);
            }
            // EOF: the host stopped writing. A dead host can never answer approvals again,
            // so cancel the whole run (fail-closed would only defer the hang to the next
            // LLM round — #51's sibling defect). Normal shutdown also lands here after
            // runCts cancellation, where Cancel() is a no-op — but a *fast* host may close
            // stdin before ExecuteAsync returns, so Cancel() can also hit a disposed CTS.
            TryCancel(runCts);
        }
        catch (OperationCanceledException)
        {
            // Run shutting down; the finally below denies all pending requests.
        }
        catch (Exception)
        {
            // stdin broke: the host is gone. Deny everything and cancel the run.
            TryCancel(runCts);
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

        var hostTools = _runtime.CreateHostToolPool();
        var toolRegistry = CreateProfileToolRegistry(
            hostTools,
            insightaDefinition,
            request.AllowedToolNames);

        // D6（设计 §2 矩阵）：profile run 恒为 FullAccess——descriptor 白名单若列了 ask_user，
        // 以 no-op ask 呈现（明确的“自行决定”信号），绝不挂阻塞式 IPC 等待。
        if (insightaDefinition.ToolNames.Contains("ask_user", StringComparer.Ordinal))
            toolRegistry.Register(_runtime.CreateNoOpAskUser());

        var capabilities = AgentCapabilityOptions.FromSubagentRequest(insightaDefinition.Capabilities, hostTools);
        // P5 记忆项目内化：profile 子代理继承宿主项目身份（§16.2，经 ToolExecutionContext 透出）
        var workDir = Directory.GetCurrentDirectory();
        var project = await _projectStore.UpsertAsync(workDir).ConfigureAwait(false);
        var options = new AgentCreationOptions
        {
            Config = _config,
            Auth = auth,
            LlmClient = client,
            Model = model,
            ToolRegistry = toolRegistry,
            SkillRegistry = _runtime.CreateSkillRegistry(),
            // 无身份摘要服务（usage-statistics-design.md §3.3）：profile 子代理会话 id 后生成，
            // 服务侧 SessionId 空则防御跳过——子代理压缩暂不记账（已知限制），绝不写错误归账。
            SummaryService = _runtime.CreateSummaryService(auth, modelReference),
            McpRegistry = _runtime.CreateMcpRegistry(),
            IsInteractiveSession = false,
            // profile 隐含 FullAccess（静态预授权，设计 §2 矩阵）；显式 Default 已在 ValidateRequest 拒绝。
            PermissionPolicy = PermissionPolicy.FullAccess,
            CapabilityOptions = capabilities,
            ProjectId = project.Id,
            ProjectName = project.Name,
            AgentConfigOverride = CreateProfile(insightaDefinition, model, capabilities)
        };

        return new ResolvedProfile(client, options);
    }

    /// <summary>
    /// P5 记忆项目内化：宿主权威解析当前项目身份。resume 会话按 ProjectId 精确回查
    /// （项目被删则降级按 workDir upsert）；新会话按 workDir Upsert（命中复用/未命中注册）。
    /// </summary>
    private async Task<ProjectRecord?> ResolveProjectAsync(ChatSession session)
    {
        if (session.ProjectId is { } pid)
        {
            var resolved = await _projectStore.ResolveAsync(pid).ConfigureAwait(false);
            if (resolved != null) return resolved;
        }

        var workDir = session.WorkDir ?? Directory.GetCurrentDirectory();
        return await _projectStore.UpsertAsync(workDir).ConfigureAwait(false);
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
            var existing = await ChatSession.LoadAsync(_sessionManager, sessionId).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Session '{sessionId}' was not found.");
            // 仅 profile 分支校验模型一致性（profile 锁模型）；普通 run 的单次覆盖是合法场景（§5.2）。
            // StripProviderPrefix 消化存量 chat 会话（model 列为完整引用）：只比裸 modelId。
            var existingModelId = CliConfig.StripProviderPrefix(existing.Model);
            if (validateModel && !string.Equals(existingModelId, model.ModelId, StringComparison.Ordinal))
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
        var project = await _projectStore.UpsertAsync(workDir).ConfigureAwait(false);
        var record = await _sessionManager.CreateSessionAsync(
            model.ModelId,
            provider,
            userId: AgentFactory.GetOrCreateUserId(),
            workDir: workDir,
            projectId: project.Id,
            modelOverrides: createOverrides).ConfigureAwait(false);
        return new ChatSession(_sessionManager, record);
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

        // 旧记录映射（§6.5）：无 model_overrides 时 primary 会话来源从会话快照拼 key。
        // ToModelReference 读取宽容：统一前 chat 会话的 model 列是完整引用（含 '/'），直接用；
        // 统一后的新格式（裸 modelId + provider 分列）按 provider/model 拼接——双前缀缺陷根除。
        var sessionPrimary = sessionSet?.Primary.Model
            ?? (sessionSet is null ? CliConfig.ToModelReference(session.Model, session.Provider) : null);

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

    private ToolRegistry CreateProfileToolRegistry(
        ToolRegistry hostTools,
        InsightaSubagentDefinition definition,
        IReadOnlyList<string>? allowedToolNames)
    {
        // 正向投影统一入口（设计 §4）：委派族结构性消失，池缺失按交集静默丢弃。
        // descriptor 声明的 ask_user 由 ResolveProfileAsync 以 no-op 承接（D6）。
        return CliAgentRuntime.CreateSubagentToolPool(
            definition.Id,
            definition.ToolNames,
            hostTools,
            allowedToolNames);
    }

    private AgentConfig CreateProfile(
        InsightaSubagentDefinition definition,
        ModelEntry model,
        AgentCapabilityOptions capabilities)
    {
        return new AgentConfig
        {
            Id = definition.Id,
            Name = definition.Name,
            Model = model.ModelId,
            CustomInstructions = AppendRuntimeConstraints(definition.Instructions, capabilities),
            MaxTokens = definition.MaxTokens,
            MaxToolRounds = ResolveSubagentMaxToolRounds(definition),
            IncludeProjectInstructions = definition.IncludeProjectInstructions,
            // 硬规则无条件排除：todo（子代理无会话清单语义）。委派族已由正向投影结构性
            // 移出子代理 registry（设计 §4），黑名单不再承担该职责；
            // capabilities 组的排除由 AgentFactory 统一追加（CapabilityOptions.ToExcludedToolNames）。
            ExcludedToolNames = [.. TodoToolNames]
        };
    }

    /// <summary>子代理 MaxToolRounds fallback：per-definition 优先，缺省读全局配置（subagent-config-design.md §3.4）。</summary>
    private int ResolveSubagentMaxToolRounds(InsightaSubagentDefinition definition) =>
        definition.MaxToolRounds ?? _config.Subagent.DefaultMaxToolRounds;

    private static string AppendRuntimeConstraints(
        string instructions,
        AgentCapabilityOptions capabilities)
    {
        var constraints = new List<string>
        {
            "This invocation cannot delegate work to another agent.",
            "This invocation is non-interactive; no tool approval prompt is available."
        };
        if (!capabilities.UseSkills)
            constraints.Add("Skill tools are unavailable. Do not attempt to list or activate skills.");
        if (!capabilities.UseMcp)
            constraints.Add("MCP tools are unavailable. Do not attempt to discover or activate MCP tools.");
        if (!capabilities.UseMemory)
            constraints.Add("Memory tools are unavailable. Do not attempt to search or change memories.");
        constraints.Add("Todo tools are unavailable. Do not attempt to read or write the session task list.");
        constraints.Add("Use only the tools exposed in this invocation.");

        var section = "### Runtime constraints\n" +
            string.Join("\n", constraints.Select(constraint => $"- {constraint}"));
        return string.IsNullOrWhiteSpace(instructions)
            ? section
            : $"{instructions.TrimEnd()}\n\n{section}";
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

        if (request.PermissionPolicy == PermissionPolicy.Default && !string.IsNullOrWhiteSpace(request.ProfileId))
            throw new InvalidOperationException(
                "The default permission policy cannot be combined with --profile: " +
                "profiles are statically pre-authorized (full-access implied). Omit --permission-policy or pass full-access.");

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
}
