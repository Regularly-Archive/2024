using System.Runtime.InteropServices;
using InsightaAI.Agent.Cli.Services;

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
}