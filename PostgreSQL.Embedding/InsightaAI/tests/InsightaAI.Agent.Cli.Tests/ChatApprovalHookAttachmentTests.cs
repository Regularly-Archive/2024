using InsightaAI.Agent;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Hooks;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Apps.Chat;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Hooks;
using InsightaAI.Agent.Security;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Skills;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.Agent.Tools;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// ChatApplication.CreateAgentAsync helper 的行为锁定（refactor/agentfactory-kernel 补验）。
/// chat 的两个 Agent 构造点（ExecuteAsync 初始创建 + /model 重建）共用此 helper——
/// 锁定 helper 即锁定两条路径的审批 hook 存续语义：Default 挂 TerminalPermissionHook、
/// FullAccess 不挂（SecurityPolicyHook 由 factory 无条件链首，与本 helper 正交）。
/// </summary>
public sealed class ChatApprovalHookAttachmentTests
{
    private static readonly InsightaAI.LLM.LlmClientFactory LlmClientFactory = new();

    private static ChatApplication CreateApp(ISessionManager sessionManager)
    {
        var config = new CliConfig { PrimaryModel = "test/model" };
        var factory = new AgentFactory(sessionManager, LoggerFactory.Create(_ => { }), LlmClientFactory);
        return new ChatApplication(
            sessionManager,
            new InsightaAI.Agent.Storage.Projects.JsonProjectStore(Path.Combine(Path.GetTempPath(), "insighta-cli-tests", "projects.json")),
            factory,
            LlmClientFactory,
            config,
            CliBootstrap.Initialize(config));
    }

    private static AgentCreationOptions Options(PermissionPolicy policy) => new()
    {
        Config = new CliConfig { PrimaryModel = "test/model" },
        Auth = new AuthConfig(),
        LlmClient = new MockLlmClient(),
        Model = new ModelEntry { ModelId = "test-model", MaxTokens = 128, ContextWindow = 4096 },
        ToolRegistry = new ToolRegistry(),
        SkillRegistry = new SkillRegistry(),
        SummaryService = new SummaryService(new SummaryOptions
        {
            Model = "test/model",
            ClientFactory = _ => new MockLlmClient()
        }),
        PermissionPolicy = policy
    };

    private static ISessionManager NewStorage() =>
        TestSessionStorage.CreateManager(Path.Combine(Path.GetTempPath(), "insighta-chat-helper-tests", Guid.NewGuid().ToString("N")));

    private static List<IToolHook> ToolHooks(Agent agent)
    {
        // AgentFactoryTests.GetToolHooks 同姿势：反射 _toolHooks 私有字段
        var field = typeof(Agent).GetField("_toolHooks", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var hooks = Assert.IsAssignableFrom<IReadOnlyList<IToolHook>>(field?.GetValue(agent));
        return hooks.ToList();
    }

    [Fact]
    public async Task Helper_DefaultPolicy_AttachesTerminalApprovalHook()
    {
        var app = CreateApp(NewStorage());
        using var agent = await app.CreateAgentAsync(Options(PermissionPolicy.Default), PermissionPolicy.Default);

        var hooks = ToolHooks(agent);
        Assert.Contains(hooks, h => h is TerminalPermissionHook);
        Assert.Contains(hooks, h => h is SecurityPolicyHook);
    }

    [Fact]
    public async Task Helper_FullAccessPolicy_DoesNotAttachApprovalHook()
    {
        var app = CreateApp(NewStorage());
        using var agent = await app.CreateAgentAsync(Options(PermissionPolicy.FullAccess), PermissionPolicy.FullAccess);

        var hooks = ToolHooks(agent);
        Assert.DoesNotContain(hooks, h => h is TerminalPermissionHook);
        Assert.Contains(hooks, h => h is SecurityPolicyHook);
    }
}
