using InsightaAI.Agent.Models;
using InsightaAI.Agent.Tools.BuiltIn;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Harness.Local;
using InsightaAI.Agent.Vision;
using Microsoft.Extensions.DependencyInjection;
using InsightaAI.Agent.Tools;

namespace InsightaAI.Agent.Extensions;

/// <summary>
/// 内置工具扩展方法
/// </summary>
public static class BuiltInToolsExtensions
{
    /// <summary>
    /// 注册默认的 Shell 执行器和文件系统实现
    /// </summary>
    public static IServiceCollection AddBuiltInToolServices(this IServiceCollection services)
    {
        // 注册默认实现（如果尚未注册）
        services.TryAddSingleton<IShellExecutor, LocalShellExecutor>();
        services.TryAddSingleton<IFileSystem, LocalFileSystem>();
        services.TryAddSingleton<IPathValidator, LocalPathValidator>();
        services.TryAddSingleton<IVisionService, VisionService>();
        services.TryAddSingleton<IScreenCaptureService, ScreenCaptureService>();
        // 同文件变更串行化闸门（per-agent 单例；与 FileReadState 同生命周期语义）
        services.TryAddSingleton<FileMutationGate, FileMutationGate>();

        return services;
    }

    /// <summary>
    /// 向 ToolRegistry 注册所有内置工具
    /// </summary>
    /// <param name="registry">工具注册表</param>
    /// <param name="shellExecutor">Shell 执行器（可选，不提供则使用本地实现）</param>
    /// <param name="fileSystem">文件系统（可选，不提供则使用本地实现）</param>
    /// <param name="pathValidator">路径校验器（可选，不提供则使用本地实现）</param>
    /// <param name="parallelToolExecution">
    /// 宿主是否并行执行工具；仅影响 todo 工具说明中 "multiple in_progress" 的措辞，
    /// 串行宿主不应给出运行时无法兑现的许可。
    /// </param>
    /// <returns></returns>
    public static ToolRegistry AddBuiltInTools(
        this ToolRegistry registry,
        IShellExecutor? shellExecutor = null,
        IFileSystem? fileSystem = null,
        IPathValidator? pathValidator = null,
        bool parallelToolExecution = true,
        FileMutationGate? mutationGate = null)
    {
        // 使用提供的实现或创建默认实现
        shellExecutor ??= new LocalShellExecutor();
        fileSystem ??= new LocalFileSystem();
        pathValidator ??= new LocalPathValidator();
        mutationGate ??= new FileMutationGate();

        // 创建共享的文件读取状态
        var readState = new FileReadState();

        // 注册接口模式的工具（三文件工具共享 gate：同文件操作串行化，
        // tool-args-and-file-serialization-design.md §2 层 2）
        registry.Register(new FileReadTool(fileSystem, readState, mutationGate));
        registry.Register(new FileWriteTool(fileSystem, pathValidator, readState, mutationGate));
        registry.Register(new FileEditTool(fileSystem, pathValidator, readState, mutationGate));
        registry.Register(new GrepTool(fileSystem));
        registry.Register(new GlobTool(fileSystem));
        registry.Register(new BashTool(shellExecutor));
        registry.Register(new WhereAmITool());
        registry.Register(new WebFetchTool());
        registry.Register(new WebSearchTool());
        registry.Register(new VisionTool());
        registry.Register(new CaptureScreenTool());
        registry.Register(new TodoTool(parallelToolExecution));

        // 注册 Attribute 模式的工具（扫描当前程序集）
        // 注意：WebFetchTool 和 WebSearchTool 已改为 IToolExecutor 模式，不再使用 Attribute
        // registry.FromAssembly(typeof(WebSearchTool).Assembly);

        return registry;
    }

    /// <summary>
    /// 向 ToolRegistry 注册内置工具（使用 DI 容器中的服务）
    /// </summary>
    public static ToolRegistry AddBuiltInTools(
        this ToolRegistry registry,
        IServiceProvider serviceProvider,
        bool parallelToolExecution = true)
    {
        var shellExecutor = serviceProvider.GetService<IShellExecutor>() ?? new LocalShellExecutor();
        var fileSystem = serviceProvider.GetService<IFileSystem>() ?? new LocalFileSystem();
        var pathValidator = serviceProvider.GetService<IPathValidator>() ?? new LocalPathValidator();
        var mutationGate = serviceProvider.GetService<FileMutationGate>();

        return registry.AddBuiltInTools(shellExecutor, fileSystem, pathValidator, parallelToolExecution, mutationGate);
    }
}

/// <summary>
/// ServiceCollection 扩展方法（用于 TryAdd 模式）
/// </summary>
internal static class ServiceCollectionExtensions
{
    public static void TryAddSingleton<TService, TImplementation>(
        this IServiceCollection services)
        where TService : class
        where TImplementation : class, TService
    {
        if (!services.Any(d => d.ServiceType == typeof(TService)))
        {
            services.AddSingleton<TService, TImplementation>();
        }
    }
}
