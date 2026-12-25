using InsightaAI.Agent.Cli.Apps.Chat;
using InsightaAI.Agent.Cli.Apps.Config;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Apps.Run;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Cli.Services.Inbox;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.Agent.Storage.Usage;
using InsightaAI.Agents.Subagents.Catalog;
using InsightaAI.LLM.Anthropic;
using InsightaAI.LLM.Extensions;
using InsightaAI.LLM.Gemini;
using InsightaAI.LLM.OpenAI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using System.CommandLine;
using System.Text;

namespace InsightaAI.Agent.Cli;

public class Program
{
    public static async Task<int> Main(string[] args)
    {
        // 设置控制台编码为 UTF-8（修复全局工具模式下特殊字符显示为问号的问题）
        Console.OutputEncoding = Encoding.UTF8;
        var cliConfig = CliConfig.Load();
        var bootstrap = CliBootstrap.Initialize(cliConfig);
        CliCulture.Configure(bootstrap.Language);

        // 初始化文件日志（~/.insighta/logs/insighta-{date}.log）
        InitLogger();

        // 创建 CLI 根 Host。命令行解析仍由 System.CommandLine 负责，
        // 共享基础设施和命令对象由 Host DI 管理。
        // 注：Telemetry 已改为会话级懒加载（见 ChatApplication.ExecuteAsync），
        // 仅进入 chat 会话时初始化 OTLP，管理命令（--help/config 等）零遥测开销。
        var hostBuilder = Host.CreateApplicationBuilder(args);
        hostBuilder.Logging.ClearProviders();
        hostBuilder.Logging.AddSerilog(Log.Logger, dispose: false);
        hostBuilder.Services.AddSingleton(cliConfig);
        hostBuilder.Services.AddSingleton(bootstrap);
        // 会话存储（session-storage-sqlite-design §6.3 切换策略）：索引族已切 SQLite
        // （insighta.db，WAL），正文族保持 JSONL（messages.jsonl 直读协议冻结，desktop 依赖），
        // 会话目录族不变（~/.insighta/sessions/{id}/）。
        // m2：ISessionStore/IMessageStore/ISessionDirectoryProvider 不进公共容器——
        // ISessionManager 是唯一公共面，防越级消费；实现经工厂显式组装（与 TestSessionStorage 同构）。
        hostBuilder.Services.AddSingleton<ISessionManager>(sp =>
        {
            var insightaRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".insighta");
            var sessionsRoot = Path.Combine(insightaRoot, "sessions");
            return new SessionManager(
                new SqliteSessionStore(
                    Path.Combine(insightaRoot, "insighta.db"),
                    sp.GetRequiredService<ILogger<SqliteSessionStore>>()),
                new JsonlMessageStore(sessionsRoot),
                new DefaultSessionDirectoryProvider(sessionsRoot));
        });
        // 项目注册表：与 sessions 同库（insighta.db projects 表，P3 已迁移存量）。
        // 应用层（Chat/Run）经构造注入 IProjectStore——不感知 jsonl/SQLite 存储细节；
        // 旧的 JsonProjectStore 静态实例已移除（projects.json 已被 P3 归档为 .migrated）。
        hostBuilder.Services.AddSingleton<IProjectStore>(sp =>
        {
            var insightaRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".insighta");
            return new SqliteProjectStore(
                Path.Combine(insightaRoot, "insighta.db"),
                sp.GetRequiredService<ILogger<SqliteProjectStore>>());
        });
        // Token 用量存储：与 sessions/projects 同库（insighta.db token_usages 表，WAL）。
        // AgentFactory 可选注入，用作 turn 结束 hook 的落库通道；命令层与后续 usage 命令共用同一抽象。
        hostBuilder.Services.AddSingleton<ITokenUsageStore>(sp =>
        {
            var insightaRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".insighta");
            return new SqliteTokenUsageStore(
                Path.Combine(insightaRoot, "insighta.db"),
                sp.GetRequiredService<ILogger<SqliteTokenUsageStore>>());
        });
        hostBuilder.Services.AddScoped<IAgentFactory, AgentFactory>();
        hostBuilder.Services.AddScoped<IChatApplication, ChatApplication>();
        hostBuilder.Services.AddScoped<RunApplication>();
        if (HandoffInbox.IsSupported)
        {
            hostBuilder.Services.AddScoped<ILocalInbox>(sp => new HandoffInbox(sp.GetRequiredService<ISessionManager>(),
                logger: sp.GetService<ILogger<HandoffInbox>>()));
        }
        hostBuilder.Services.AddSingleton<ISecretPrompter, ConsoleSecretPrompter>();
        hostBuilder.Services.AddScoped<ConfigApplication>();
        hostBuilder.Services.AddScoped<SessionsCommand>();
        hostBuilder.Services.AddSingleton<ISubagentDefinitionStore, LocalSubagentDefinitionStore>();
        hostBuilder.Services.AddSingleton<SubagentsCommand>();

        // LLM 客户端工厂：带标准 resilience 管道（重试/断路器）的命名 HttpClient，
        // 所有 LLM 调用共享。重试日志仅写入文件（见 InitLogger），终端 UI 无感。
        var fileLoggerFactory = LoggerFactory.Create(builder =>
            builder.AddSerilog(Log.Logger, dispose: false));
        hostBuilder.Services.AddLlmClientFactory(factory =>
        {
            factory.RegisterAdapter(new OpenAIAdapter());
            factory.RegisterAdapter(new OpenAIResponseAdapter());
            factory.RegisterAdapter(new AnthropicAdapter());
            factory.RegisterAdapter(new GeminiAdapter());
        }, retryLogger: fileLoggerFactory.CreateLogger("InsightaAI.LLM.Resilience"),
           clientLogger: fileLoggerFactory.CreateLogger("InsightaAI.LLM.Client"));

        using var host = hostBuilder.Build();
        var scopeFactory = host.Services.GetRequiredService<IServiceScopeFactory>();

        var rootCommand = new RootCommand("InsightaAI Agent CLI - Yet Another AI Agent");

        // 注册命令
        rootCommand.AddCommand(ConfigCommand.Create(scopeFactory));
        rootCommand.AddCommand(ChatCommand.Create(scopeFactory));
        rootCommand.AddCommand(RunCommand.Create(scopeFactory));
        rootCommand.AddCommand(SessionsCommand.Create(scopeFactory));
        rootCommand.AddCommand(InboxCommand.Create(scopeFactory));
        rootCommand.AddCommand(new SkillsCommand().Create());
        rootCommand.AddCommand(new McpCommand().Create());
        rootCommand.AddCommand(new ProjectCommand().Create());
        rootCommand.AddCommand(UsageCommand.Create(scopeFactory));
        rootCommand.AddCommand(host.Services.GetRequiredService<SubagentsCommand>().Create());

        // 如果没有子命令，默认运行 chat（无参直进交互是保留的核心习惯）；
        // 其余一律显式子命令分发：insighta --help 在根级列出全部顶层命令，
        // insighta chat -c 之类选项只在其所属命令线上生效，不再隐式改写
        // （旧的「首参以 - 开头自动补 chat」会劫持根级选项，TODO #40）。
        if (args.Length == 0)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var application = scope.ServiceProvider.GetRequiredService<IChatApplication>();
            return await application.RunAsync(null);
        }

        return await rootCommand.InvokeAsync(args);
    }

    private static void InitLogger()
    {
        var logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".insighta", "logs");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("InsightaAI.Agent.Memory.MemoryManager", LogEventLevel.Debug)
            // LLM HTTP 常规请求噪音（Start/Sending/Received/End 与 Polly 成功 attempt）全部静默；
            // 重试仍可见：Polly v8 重试事件为 Warning，业务侧重试日志走 InsightaAI.LLM.Resilience(Warning)。
            .MinimumLevel.Override("System.Net.Http.HttpClient.LlmClient", LogEventLevel.Warning)
            .MinimumLevel.Override("Polly", LogEventLevel.Warning)
            .WriteTo.File(
                Path.Combine(logDir, ".log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        AppDomain.CurrentDomain.ProcessExit += (_, _) => Log.CloseAndFlush();
    }
}
