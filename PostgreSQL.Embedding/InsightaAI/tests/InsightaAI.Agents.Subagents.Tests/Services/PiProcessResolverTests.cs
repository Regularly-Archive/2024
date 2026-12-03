using System.Runtime.InteropServices;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Subagents;

namespace InsightaAI.Agents.Subagents.Tests.Services;

/// <summary>
/// PiProcessResolver 四级解析链测试。npm root -g 子进程探测通过
/// NpmGlobalRootProbe 测试缝注入，真实文件布局用 temp 目录搭建。
/// </summary>
public sealed class PiProcessResolverTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _nodeDummy;

    public PiProcessResolverTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pi-resolver-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        // node 探测走显式配置绕开 PATH 依赖，但 Resolve 仍校验 File.Exists——造一个哑文件。
        _nodeDummy = Path.Combine(_tempRoot, RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "node.exe" : "node");
        File.WriteAllText(_nodeDummy, "");
        PiProcessResolver.NpmGlobalRootProbe = null;
        PiProcessResolver.PathProbe = null;
    }

    public void Dispose()
    {
        PiProcessResolver.NpmGlobalRootProbe = null;
        PiProcessResolver.PathProbe = null;
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best-effort */ }
    }

    private PiProcessOptions Options => new() { NodeExecutablePath = _nodeDummy };

    /// <summary>在指定目录搭一个 npm 全局布局：node_modules/&lt;scope&gt;/pi-coding-agent + package.json bin。</summary>
    private string CreatePackage(string shimDirectory)
    {
        var packageRoot = Path.Combine(
            shimDirectory, "node_modules", "@earendil-works", "pi-coding-agent");
        Directory.CreateDirectory(packageRoot);
        File.WriteAllText(
            Path.Combine(packageRoot, "package.json"),
            """{ "bin": { "pi": "dist/bundle/cli.js" } }""");
        Directory.CreateDirectory(Path.Combine(packageRoot, "dist", "bundle"));
        File.WriteAllText(Path.Combine(packageRoot, "dist", "bundle", "cli.js"), "// entry");
        return packageRoot;
    }

    /// <summary>模拟 PATH 上无 pi shim（隔离宿主真实安装）。</summary>
    private void StubNoShim() => PiProcessResolver.PathProbe = _ => null;

    /// <summary>npm root -g 返回的就是 node_modules 目录本身，作用域包直接位于其下（无 node_modules 段）。</summary>
    private string CreateGlobalPackage(string npmGlobalRoot)
    {
        var packageRoot = Path.Combine(npmGlobalRoot, "@earendil-works", "pi-coding-agent");
        Directory.CreateDirectory(packageRoot);
        File.WriteAllText(
            Path.Combine(packageRoot, "package.json"),
            """{ "bin": { "pi": "dist/bundle/cli.js" } }""");
        Directory.CreateDirectory(Path.Combine(packageRoot, "dist", "bundle"));
        File.WriteAllText(Path.Combine(packageRoot, "dist", "bundle", "cli.js"), "// entry");
        return packageRoot;
    }

    [Fact]
    public void Resolve_ExplicitOptionWinsOverEverything()
    {
        var shimDir = Path.Combine(_tempRoot, "shim");
        Directory.CreateDirectory(shimDir);
        var packageRoot = CreatePackage(shimDir);
        PiProcessResolver.NpmGlobalRootProbe = () => throw new InvalidOperationException("probe must not run");

        var (node, cli) = PiProcessResolver.Resolve(
            new PiProcessOptions { NodeExecutablePath = _nodeDummy, PiCliScriptPath = Path.Combine(packageRoot, "dist", "bundle", "cli.js") });

        Assert.Equal(_nodeDummy, node);
        Assert.Equal(Path.GetFullPath(Path.Combine(packageRoot, "dist", "bundle", "cli.js")), cli);
    }

    [Fact]
    public void Resolve_EnvironmentVariableUsedWhenNoExplicitOption()
    {
        StubNoShim();
        // 无 shim、无 npm 探测命中，仅环境变量指向真实脚本。
        var shimDir = Path.Combine(_tempRoot, "shim-env");
        Directory.CreateDirectory(shimDir);
        var scriptPath = Path.Combine(_tempRoot, "env-installed", "cli.js");
        Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
        File.WriteAllText(scriptPath, "// entry");

        PiProcessResolver.NpmGlobalRootProbe = () => null;
        Environment.SetEnvironmentVariable("PI_CLI_SCRIPT_PATH", scriptPath);
        try
        {
            var (node, cli) = PiProcessResolver.Resolve(Options);
            Assert.Equal(_nodeDummy, node);
            Assert.Equal(scriptPath, cli);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PI_CLI_SCRIPT_PATH", null);
        }
    }

    [Fact]
    public void Resolve_NpmGlobalRootProbeUsedWhenShimMissing()
    {
        StubNoShim();
        // shim 探测失败，npm 探测返回全局 node_modules 根（npm root -g 语义：根即 node_modules）。
        var globalRoot = Path.Combine(_tempRoot, "volta-layout");
        Directory.CreateDirectory(globalRoot);
        var packageRoot = CreateGlobalPackage(globalRoot);
        PiProcessResolver.NpmGlobalRootProbe = () => globalRoot;

        var (_, cli) = PiProcessResolver.Resolve(Options);

        Assert.Equal(Path.GetFullPath(Path.Combine(packageRoot, "dist", "bundle", "cli.js")), cli);
    }

    [Fact]
    public void Resolve_NpmProbeFails_ThrowsWithActionableMessage()
    {
        StubNoShim();
        PiProcessResolver.NpmGlobalRootProbe = () => null;
        Environment.SetEnvironmentVariable("PI_CLI_SCRIPT_PATH", null);

        var ex = Assert.Throws<InvalidOperationException>(() => PiProcessResolver.Resolve(Options));
        Assert.Contains("PI_CLI_SCRIPT_PATH", ex.Message);
    }

    [Fact]
    public void Resolve_NpmProbeReturnsNonexistentRoot_FallsThroughToError()
    {
        StubNoShim();
        PiProcessResolver.NpmGlobalRootProbe = () => Path.Combine(_tempRoot, "does-not-exist");
        Environment.SetEnvironmentVariable("PI_CLI_SCRIPT_PATH", null);

        Assert.Throws<InvalidOperationException>(() => PiProcessResolver.Resolve(Options));
    }

    [Fact]
    public void Resolve_PackageJsonWithoutPiBin_NpmProbePackageRejected()
    {
        StubNoShim();
        var globalRoot = Path.Combine(_tempRoot, "broken-package");
        var packageRoot = Path.Combine(globalRoot, "@earendil-works", "pi-coding-agent");
        Directory.CreateDirectory(packageRoot);
        File.WriteAllText(Path.Combine(packageRoot, "package.json"), """{ "main": "nope.js" }""");
        PiProcessResolver.NpmGlobalRootProbe = () => globalRoot;
        Environment.SetEnvironmentVariable("PI_CLI_SCRIPT_PATH", null);

        Assert.Throws<InvalidOperationException>(() => PiProcessResolver.Resolve(Options));
    }

    /// <summary>Default IPC run 子进程 stdin 契约（AGENTS.md）：探测进程绝不继承宿主 stdin/stderr。</summary>
    [Fact]
    public void NpmProbeStartInfo_ObeysDefaultIpcChildStdinContract()
    {
        var startInfo = PiProcessResolver.CreateNpmProbeStartInfo();

        Assert.True(startInfo.RedirectStandardInput);   // Start 后立即 Close 给 EOF
        Assert.True(startInfo.RedirectStandardError);   // 排空防背压
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.False(startInfo.UseShellExecute);
        // 命令形状锁定：Windows 走 cmd.exe /c 包装（npm.cmd 是批处理），其余平台直接 spawn npm。
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.Equal("cmd.exe", startInfo.FileName);
            Assert.Equal("/c npm root -g", startInfo.Arguments);
        }
        else
        {
            Assert.Equal("npm", startInfo.FileName);
            Assert.Equal("root -g", startInfo.Arguments);
        }
    }

    /// <summary>
    /// 真实 PATH 分支（不走 PathProbe 缝）：按 PATH 顺序扫多目录，首个候选布局失配不放弃。
    /// 临时 PATH 前置测试目录、保留原 PATH 尾部——并行运行的 adapter 测试仍能从原 PATH 找到 node。
    /// </summary>
    [Fact]
    public void Resolve_RealPathScan_ContinuesPastFirstLayoutMismatch()
    {
        // 第一目录：项目 .bin shim（pi.cmd），包不存在——两种布局都失配。
        var brokenDir = Path.Combine(_tempRoot, "real-broken", "node_modules", ".bin");
        Directory.CreateDirectory(brokenDir);
        File.WriteAllText(Path.Combine(brokenDir, "pi.cmd"), "@echo off");
        // 第二目录：全局布局 shim（pi），包完整。
        var goodDir = Path.Combine(_tempRoot, "real-global");
        Directory.CreateDirectory(goodDir);
        File.WriteAllText(Path.Combine(goodDir, "pi"), "#!/bin/sh");
        var packageRoot = CreatePackage(goodDir);

        PiProcessResolver.PathProbe = null;   // 走真实 PATH 分支
        PiProcessResolver.NpmGlobalRootProbe = () => throw new InvalidOperationException("npm probe must not run");
        Environment.SetEnvironmentVariable("PI_CLI_SCRIPT_PATH", null);
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var testPath = brokenDir + Path.PathSeparator + goodDir;
        Environment.SetEnvironmentVariable("PATH",
            string.IsNullOrEmpty(originalPath) ? testPath : testPath + Path.PathSeparator + originalPath);
        try
        {
            var (_, cli) = PiProcessResolver.Resolve(Options);
            Assert.Equal(Path.GetFullPath(Path.Combine(packageRoot, "dist", "bundle", "cli.js")), cli);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }
    }

    /// <summary>desktop npm-run-dev 链的项目 shim（node_modules/.bin）应命中项目布局，不触发 npm 探测。</summary>
    [Fact]
    public void Resolve_ProjectLayoutShim_ResolvesWithoutNpmProbe()
    {
        var projectRoot = Path.Combine(_tempRoot, "desktop-project");
        var shimDir = Path.Combine(projectRoot, "node_modules", ".bin");
        Directory.CreateDirectory(shimDir);
        var shim = Path.Combine(shimDir, "pi.cmd");
        File.WriteAllText(shim, "@echo off");
        var packageRoot = Path.Combine(projectRoot, "node_modules", "@earendil-works", "pi-coding-agent");
        Directory.CreateDirectory(Path.Combine(packageRoot, "dist", "bundle"));
        File.WriteAllText(Path.Combine(packageRoot, "package.json"), """{ "bin": { "pi": "dist/bundle/cli.js" } }""");
        File.WriteAllText(Path.Combine(packageRoot, "dist", "bundle", "cli.js"), "// entry");

        PiProcessResolver.PathProbe = name => name == "pi.cmd" ? shim : null;
        PiProcessResolver.NpmGlobalRootProbe = () => throw new InvalidOperationException("npm probe must not run");
        Environment.SetEnvironmentVariable("PI_CLI_SCRIPT_PATH", null);

        var (_, cli) = PiProcessResolver.Resolve(Options);

        Assert.Equal(Path.GetFullPath(Path.Combine(packageRoot, "dist", "bundle", "cli.js")), cli);
    }

    /// <summary>首个 PATH 候选布局失配不放弃：继续扫后续候选（项目 shim shadows 全局 shim 场景）。</summary>
    [Fact]
    public void Resolve_FirstShimLayoutMismatch_ContinuesScanning()
    {
        // 第一个候选：项目 .bin shim，但包不存在（两种布局都失配）。
        var brokenShimDir = Path.Combine(_tempRoot, "broken-project", "node_modules", ".bin");
        Directory.CreateDirectory(brokenShimDir);
        var brokenShim = Path.Combine(brokenShimDir, "pi.cmd");
        File.WriteAllText(brokenShim, "@echo off");
        // 第二个候选：全局布局 shim，包完整。
        var globalShimDir = Path.Combine(_tempRoot, "global-bin");
        Directory.CreateDirectory(globalShimDir);
        var globalShim = Path.Combine(globalShimDir, "pi");
        File.WriteAllText(globalShim, "#!/bin/sh");
        var packageRoot = CreatePackage(globalShimDir);

        PiProcessResolver.PathProbe = name => name switch
        {
            "pi.cmd" => brokenShim,
            "pi" => globalShim,
            _ => null,
        };
        PiProcessResolver.NpmGlobalRootProbe = () => throw new InvalidOperationException("npm probe must not run");
        Environment.SetEnvironmentVariable("PI_CLI_SCRIPT_PATH", null);

        var (_, cli) = PiProcessResolver.Resolve(Options);

        Assert.Equal(Path.GetFullPath(Path.Combine(packageRoot, "dist", "bundle", "cli.js")), cli);
    }
}
