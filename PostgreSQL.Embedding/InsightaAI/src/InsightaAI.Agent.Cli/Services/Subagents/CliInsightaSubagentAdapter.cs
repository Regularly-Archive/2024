using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Hooks;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Definitions;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Agent.Cli.Services.AgentHost;
using System.Text;

namespace InsightaAI.Agent.Cli.Services.Subagents;

/// <summary>
/// CLI host adapter for Insighta-runtime subagents. It owns session/profile/tool preparation;
/// the shared Subagents package intentionally knows none of those CLI or Agent details.
/// </summary>
public sealed class CliInsightaSubagentAdapter : ISubagentAdapter
{
    private static readonly string[] TodoToolNames = InsightaAI.Agent.Tools.BuiltIn.TodoToolNames.All.ToArray();

    private readonly IAgentFactory _agentFactory;
    private readonly ISessionManager _sessionManager;
    private readonly InsightaAI.LLM.LlmClientFactory _llmClientFactory;

    /// <summary>
    /// Runtime-lifetime singleton: holds only app-level services. The per-assembly parent
    /// template rides <see cref="SubagentInvocationContext.HostTemplate"/> per invocation
    /// (foundation design §3.0 adapter singletonization) — stateless, so safe under the
    /// parallel delegations of delegate_batch. A true application singleton is blocked only
    /// by IAgentFactory's Scoped lifetime; it upgrades losslessly once that changes.
    /// </summary>
    public CliInsightaSubagentAdapter(
        IAgentFactory agentFactory,
        ISessionManager sessionManager,
        InsightaAI.LLM.LlmClientFactory llmClientFactory)
    {
        ArgumentNullException.ThrowIfNull(agentFactory);
        ArgumentNullException.ThrowIfNull(sessionManager);
        ArgumentNullException.ThrowIfNull(llmClientFactory);
        _agentFactory = agentFactory;
        _sessionManager = sessionManager;
        _llmClientFactory = llmClientFactory;
    }

    public bool CanInvoke(SubagentDefinition definition) => definition is InsightaSubagentDefinition;

    public async Task<SubagentInvocationResult> InvokeAsync(
        SubagentInvocationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Definition is not InsightaSubagentDefinition definition)
            throw new InvalidOperationException("The CLI Insighta adapter requires an Insighta subagent definition.");
        if (string.IsNullOrWhiteSpace(request.Context.UserId))
            throw new InvalidOperationException("CLI subagent invocations require a host-validated user ID.");
        if (string.IsNullOrWhiteSpace(request.Context.InvocationId))
            throw new InvalidOperationException("CLI subagent invocations require a host-generated invocation ID.");
        var hostTemplate = request.Context.HostTemplate as CliHostTemplate
            ?? throw new InvalidOperationException("CLI subagent invocations require a host template.");
        var template = hostTemplate.Template;

        // 子代理审批策略（设计 §2/§7）：config 继承（CliConfig.Subagent.Approval），run 协议不携带。
        // Passthrough 需要父通道；无通道降级 Silent + Warning——Silent 是静态预授权基线，
        // 降级不是基线之上的权限放大。
        var approvalChannel = hostTemplate.Channel;
        var passthroughActive = template.Config.Subagent.Approval == SubagentApprovalPolicy.Passthrough
            && approvalChannel is not null;
        if (template.Config.Subagent.Approval == SubagentApprovalPolicy.Passthrough && approvalChannel is null)
        {
            Console.Error.WriteLine(
                $"Warning: subagent_approval is passthrough but no interaction channel exists — '{definition.Id}' runs silently (static preauthorization).");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var model = ResolveModel(definition, template);
        var profile = CreateProfile(definition, model, template);
        var tools = CreateRestrictedToolRegistry(definition, template, request.AllowedToolNames,
            passthroughActive ? approvalChannel : null, request.Context.InvocationId);
        var session = await GetOrCreateSessionAsync(request, model, cancellationToken);
        var history = (await _sessionManager.GetMessagesAsync(session.Id))
            .Select(record => record.ToLlmMessage())
            .ToList();
        var options = template with
        {
            LlmClient = model.Client,
            Model = model.Entry,
            ToolRegistry = tools,
            SessionId = session.Id,
            UserId = request.Context.UserId,
            IsInteractiveSession = false,
            AgentConfigOverride = profile,
            // Definition 的请求语义（Enable*=true 意为"我要用"）映射为授予语义，
            // 并按 host 池实际暴露过滤——请求了池中没有的组保持关闭而非事后报错
            CapabilityOptions = AgentCapabilityOptions.FromSubagentRequest(
                definition.Capabilities, template.ToolRegistry)
        };

        using var agent = await _agentFactory.CreateAsync(options, cancellationToken);
        if (passthroughActive)
        {
            // 创建后注入（设计 §4.2）：SecurityPolicyHook 已在 factory 内链首，Deny 立即返回，
            // deny_list 不可绕过；IsInteractiveSession 保持 false（不翻转）。
            agent.AddHook(new SubagentPassthroughHook(approvalChannel!, definition.Id, request.Context.InvocationId));
        }
        await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
        {
            Kind = SubagentProgressKind.Started,
            Message = $"{definition.Name} started.",
            ChildSessionId = session.Id,
            SessionFile = BuildSessionFilePath(session.Id),
            Status = SubagentRunStatus.Running
        }, cancellationToken);

        AgentResult? result = null;
        var streamedOutput = new StringBuilder();
        var textBuffer = new StringBuilder();
        await foreach (var agentEvent in agent.RunStreamAsync(request.Input, new AgentContext
        {
            SessionId = session.Id,
            History = history
        }, cancellationToken))
        {
            switch (agentEvent)
            {
                case AgentLlmStreamEvent { StreamEvent: TextDeltaEvent { Delta: { Length: > 0 } text } }:
                    streamedOutput.Append(text);
                    // 行缓冲：TextDelta 是逐 token 碎片，直接透传会让进度窗口按换行切出
                    // 大量残行（如代码引用、标点碎片）。攒满完整行再上报，结尾冲刷残余。
                    foreach (var (line, isComplete) in DrainBufferedLines(textBuffer, text))
                    {
                        await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
                        {
                            Kind = SubagentProgressKind.Output,
                            Text = isComplete ? line + "\n" : line
                        }, cancellationToken);
                    }
                    break;

                case AgentRoundStartEvent round:
                    await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
                    {
                        Kind = SubagentProgressKind.Status,
                        Message = $"{definition.Name} started round {round.Round}.",
                        Round = round.Round
                    }, cancellationToken);
                    break;

                case AgentToolStartEvent tool:
                    await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
                    {
                        Kind = SubagentProgressKind.Status,
                        Message = $"{definition.Name} is using {tool.ToolName}.",
                        ToolName = tool.ToolName
                    }, cancellationToken);
                    break;

                case AgentToolProgressEvent toolProgress:
                    var progress = toolProgress.Progress;
                    await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
                    {
                        Kind = progress.Kind == ToolProgressKind.Output
                            ? SubagentProgressKind.Output
                            : SubagentProgressKind.Status,
                        Message = progress.Message,
                        Text = progress.Text,
                        Stream = progress.Stream switch
                        {
                            ToolOutputStream.Stdout => SubagentOutputStream.Stdout,
                            ToolOutputStream.Stderr => SubagentOutputStream.Stderr,
                            _ => null
                        }
                    }, cancellationToken);
                    break;

                case AgentTurnEndEvent turnEnd:
                    result = turnEnd.Result;
                    break;
            }
        }

        result ??= new AgentResult { Status = AgentStatus.Failed, Error = "Subagent did not produce a completion event." };
        var output = result.Message?.Content.OfType<TextBlock>().FirstOrDefault()?.Text;
        if (string.IsNullOrEmpty(output))
            output = streamedOutput.ToString();

        var invocationStatus = result.Status switch
        {
            AgentStatus.Completed => SubagentInvocationStatus.Completed,
            _ => SubagentInvocationStatus.Failed
        };

        // 冲刷行缓冲中未换行的残余文本，避免结尾内容滞留在缓冲里
        var residual = textBuffer.ToString();
        if (residual.Length > 0)
        {
            textBuffer.Clear();
            await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
            {
                Kind = SubagentProgressKind.Output,
                Text = residual
            }, cancellationToken);
        }

        // 终态快照：让 progress 通道在 end 事件之前即携带最终状态（desktop 卡片实时定格）
        await ReportProgressAsync(request.Progress, new SubagentProgressUpdate
        {
            Kind = SubagentProgressKind.Status,
            Message = $"{definition.Name} {invocationStatus.ToString().ToLowerInvariant()}.",
            ChildSessionId = session.Id,
            SessionFile = BuildSessionFilePath(session.Id),
            Status = invocationStatus == SubagentInvocationStatus.Completed
                ? SubagentRunStatus.Done
                : SubagentRunStatus.Failed
        }, cancellationToken);

        return new SubagentInvocationResult
        {
            InvocationId = request.Context.InvocationId,
            SessionId = session.Id,
            SessionReference = BuildSessionFilePath(session.Id),
            Model = model.Entry.ModelId,
            ArtifactsDir = BuildArtifactsDirectory(session.Id),
            Usage = result.Usage,
            Status = invocationStatus,
            Output = output,
            Error = result.Error
        };
    }

    /// <summary>
    /// Absolute path of the child session's tool-result artifact directory. Same layout
    /// convention as <see cref="BuildSessionFilePath"/>: the session directory comes from the
    /// storage; the child path is an adapter-side convention.
    /// </summary>
    private string? BuildArtifactsDirectory(string childSessionId)
    {
        var sessionDirectory = _sessionManager.GetSessionDirectory(childSessionId);
        return sessionDirectory is null ? null : Path.Combine(sessionDirectory, "tool_results");
    }

    /// <summary>
    /// Absolute path of the child session's message log. The session directory comes from the
    /// storage (so the on-disk layout stays its private detail); only the file name is an
    /// adapter-side convention. This is what makes the delegation footer actionable for the
    /// calling agent — a bare session id is not. Returns null for storages without a layout.
    /// </summary>
    private string? BuildSessionFilePath(string childSessionId)
    {
        var sessionDirectory = _sessionManager.GetSessionDirectory(childSessionId);
        return sessionDirectory is null ? null : Path.Combine(sessionDirectory, "messages.jsonl");
    }

    private static async ValueTask ReportProgressAsync(
        ISubagentProgressReporter? reporter,
        SubagentProgressUpdate update,
        CancellationToken cancellationToken)
    {
        if (reporter is null)
            return;

        try
        {
            await reporter.ReportAsync(update, cancellationToken);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            // Progress is an optional observer path and must not fail the invocation.
        }
    }

    /// <summary>
    /// Line-buffer streaming text: accumulate deltas and yield only complete lines
    /// (with <c>isComplete = true</c>), keeping the trailing partial line buffered.
    /// </summary>
    private static IEnumerable<(string Line, bool IsComplete)> DrainBufferedLines(
        StringBuilder buffer, string delta)
    {
        buffer.Append(delta);
        while (true)
        {
            var content = buffer.ToString();
            var newlineIndex = content.IndexOf('\n');
            if (newlineIndex < 0)
                yield break;

            var line = content[..newlineIndex].TrimEnd('\r');
            buffer.Remove(0, newlineIndex + 1);
            yield return (line, true);
        }
    }

    private async Task<SessionRecord> GetOrCreateSessionAsync(
        SubagentInvocationRequest request,
        ResolvedSubagentModel model,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.Context.SessionId))
        {
            if (string.Equals(request.Context.SessionId, request.Context.ParentSessionId, StringComparison.Ordinal))
                throw new InvalidOperationException("A parent session cannot be reused as a child subagent session.");

            var existing = await _sessionManager.GetSessionAsync(request.Context.SessionId);
            if (existing == null)
                throw new InvalidOperationException($"Child session '{request.Context.SessionId}' was not found.");
            if (!string.Equals(existing.UserId, request.Context.UserId, StringComparison.Ordinal))
                throw new InvalidOperationException("Child session does not belong to the invocation user.");
            if (string.IsNullOrWhiteSpace(existing.ParentSessionId) ||
                string.IsNullOrWhiteSpace(existing.ParentInvocationId) ||
                string.IsNullOrWhiteSpace(existing.InvocationId))
            {
                throw new InvalidOperationException("Only an existing child subagent session can be reused.");
            }
            if (!string.Equals(existing.ParentSessionId, request.Context.ParentSessionId, StringComparison.Ordinal) ||
                !string.Equals(existing.ParentInvocationId, request.Context.ParentInvocationId, StringComparison.Ordinal) ||
                !string.Equals(existing.InvocationId, request.Context.InvocationId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Child session linkage does not match this subagent invocation.");
            }
            return existing;
        }

        var provider = Cli.Models.CliConfig.ParseModelReference(model.Reference).ProviderName;
        return await _sessionManager.CreateSessionAsync(
            model.Entry.ModelId,
            provider,
            userId: request.Context.UserId,
            parentSessionId: request.Context.ParentSessionId,
            parentInvocationId: request.Context.ParentInvocationId,
            invocationId: request.Context.InvocationId);
    }

    private ResolvedSubagentModel ResolveModel(InsightaSubagentDefinition definition, AgentCreationOptions template)
    {
        // A missing descriptor value deliberately means the configured primary model, not the
        // potentially session-switched model held by the parent AgentCreationOptions template.
        var modelReference = definition.Model ?? template.Config.PrimaryModel;
        CliConfig.ParseModelReference(modelReference);
        var model = template.Config.GetModel(modelReference);
        var client = LlmClientFactory.Create(_llmClientFactory, template.Auth, template.Config, modelReference);
        return new ResolvedSubagentModel(modelReference, model, client);
    }

    private AgentConfig CreateProfile(InsightaSubagentDefinition definition, ResolvedSubagentModel model, AgentCreationOptions template)
    {
        var capabilities = AgentCapabilityOptions.FromSubagentRequest(definition.Capabilities, template.ToolRegistry);
        return new AgentConfig
        {
            Id = definition.Id,
            Name = definition.Name,
            Model = model.Entry.ModelId,
            CustomInstructions = AppendRuntimeConstraints(definition.Instructions, capabilities),
            MaxTokens = definition.MaxTokens,
            MaxToolRounds = definition.MaxToolRounds ?? template.Config.Subagent.DefaultMaxToolRounds,
            IncludeProjectInstructions = definition.IncludeProjectInstructions,
            // 硬规则无条件排除：todo（父会话状态，子会话清单对父不可见）。委派族已由
            // 正向投影结构性移出子代理 registry（设计 §4），黑名单不再承担该职责；
            // capabilities 组的排除由 AgentFactory 统一追加（CapabilityOptions.ToExcludedToolNames）。
            ExcludedToolNames = [.. TodoToolNames]
        };
    }

    private static string AppendRuntimeConstraints(string instructions, AgentCapabilityOptions capabilities)
    {
        var constraints = new List<string>
        {
            "This invocation cannot delegate work to another agent."
        };

        // FromSubagentRequest 已按"请求关闭或 host 池无该组"归并为关闭，开关即最终事实
        if (!capabilities.UseSkills)
            constraints.Add("Skill tools are unavailable. Do not attempt to list or activate skills.");
        if (!capabilities.UseMcp)
            constraints.Add("MCP management tools are unavailable. Do not attempt to discover or activate MCP tools.");
        if (!capabilities.UseMemory)
            constraints.Add("Memory tools are unavailable. You may receive memory context, but do not attempt to search or change memories.");
        constraints.Add("The session todo list is managed by the parent agent. Todo tools are unavailable in this invocation.");

        constraints.Add("Use only the tools exposed in this invocation.");
        var runtimeSection = "### Runtime constraints\n" + string.Join("\n", constraints.Select(constraint => $"- {constraint}"));
        return string.IsNullOrWhiteSpace(instructions)
            ? runtimeSection
            : $"{instructions.TrimEnd()}\n\n{runtimeSection}";
    }

    private ToolRegistry CreateRestrictedToolRegistry(
        InsightaSubagentDefinition definition,
        AgentCreationOptions template,
        IReadOnlyList<string>? requestToolNames,
        ISubagentInteractionChannel? approvalChannel,
        string invocationId)
    {
        // 正向投影统一入口（设计 §4）：委派族结构性消失，池缺失按交集静默丢弃。
        // descriptor 声明的 ask_user：Passthrough 激活时经父通道透传（设计 §4.3），
        // 否则以 no-op 承接（D6）——子代理无人值守语义与 run profile 投影一致，
        // 也避免旧 descriptor 声明 ask_user 时静默丢失询问能力。
        var registry = CliAgentRuntime.CreateSubagentToolPool(
            definition.Id,
            definition.ToolNames,
            template.ToolRegistry,
            requestToolNames);
        if (definition.ToolNames is { Count: > 0 } && definition.ToolNames.Contains("ask_user", StringComparer.Ordinal))
        {
            registry.Register(approvalChannel is not null
                ? new AskUserTool((question, choices, multipleSelect) =>
                    approvalChannel.AskAsync(definition.Id, invocationId, question, choices, multipleSelect, CancellationToken.None))
                : new AskUserTool((_, _, _) => Task.FromResult(CliAgentRuntime.NoOpAskAnswer)));
        }
        return registry;
    }

    private sealed record ResolvedSubagentModel(string Reference, ModelEntry Entry, ILlmClient Client);
}
