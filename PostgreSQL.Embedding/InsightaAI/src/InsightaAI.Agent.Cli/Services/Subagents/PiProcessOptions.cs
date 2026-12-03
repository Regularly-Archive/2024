using System.Runtime.InteropServices;
using System.Text.Json;

namespace InsightaAI.Agent.Cli.Services.Subagents;

/// <summary>
/// Process-level knobs for launching the external pi CLI. Defaults resolve Node and the pi
/// entry script from the local installation; tests and exotic setups pin explicit paths.
/// </summary>
public sealed record PiProcessOptions
{
    /// <summary>Node executable. Default: resolved from PATH.</summary>
    public string? NodeExecutablePath { get; init; }

    /// <summary>
    /// Absolute path to pi's CLI entry script (<c>node_modules/@earendil-works/pi-coding-agent/dist/bundle/cli.js</c>
    /// for npm installs). Default: resolved from the <c>pi</c> shim found on PATH.
    /// </summary>
    public string? PiCliScriptPath { get; init; }

    /// <summary>Wall-clock limit for one pi invocation. The process tree is killed on expiry.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Directory pi writes its session JSONL into for this invocation. Null (default) uses an
    /// invocation-scoped directory under the parent Insighta session, so every delegation leaves
    /// a re-readable audit trail instead of relying on pi's global per-cwd session layout. Tests
    /// pin an explicit directory here.
    /// </summary>
    public string? SessionDirectory { get; init; }
}

/// <summary>Resolves the (node, cli.js) launch pair from options or the local environment.</summary>
/// <remarks>
/// CLI script resolution is a four-level chain, ordered cheapest-first:
/// 1. <see cref="PiProcessOptions.PiCliScriptPath"/> explicit configuration;
/// 2. <c>PI_CLI_SCRIPT_PATH</c> environment variable (CI/container injection point);
/// 3. PATH shim probe (pi.cmd / pi / pi.ps1; every candidate is validated against both the npm
/// global layout and the project-local node_modules layout, so a shadowing project shim does not
/// abort the scan);
/// 4. <c>npm root -g</c> sub-process probe — npm itself adapts to every version manager
/// (nvm4w, Unix nvm, Volta, Homebrew), so we never hardcode install layouts. This level also
/// covers GUI-launched processes with a truncated PATH: it only requires npm to be reachable,
/// and node availability is already guaranteed by the first hard check.
/// </remarks>
public static class PiProcessResolver
{
    /// <summary>Test seam: overrides how <c>npm root -g</c> is executed. Returns the global node_modules root or null.</summary>
    internal static Func<string?>? NpmGlobalRootProbe { get; set; }

    /// <summary>Test seam: overrides PATH lookup so tests can simulate shim presence/absence.</summary>
    internal static Func<string, string?>? PathProbe { get; set; }
    public static (string NodeExecutable, string CliScript) Resolve(PiProcessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var nodeExecutable = options.NodeExecutablePath ?? FindOnPath(GetNodeFileName());
        if (nodeExecutable is null || !File.Exists(nodeExecutable))
            throw new InvalidOperationException(
                "pi subagent requires Node.js. Install Node or set PiProcessOptions.NodeExecutablePath explicitly.");

        var cliScript = options.PiCliScriptPath
            ?? Environment.GetEnvironmentVariable("PI_CLI_SCRIPT_PATH")
            ?? ResolveCliScriptFromShim()
            ?? ResolveCliScriptFromNpmRoot();
        if (cliScript is null || !File.Exists(cliScript))
            throw new InvalidOperationException(
                "pi subagent could not locate the pi CLI entry script. Install @earendil-works/pi-coding-agent " +
                "globally, set the PI_CLI_SCRIPT_PATH environment variable, or set " +
                "PiProcessOptions.PiCliScriptPath explicitly.");

        return (nodeExecutable, cliScript);
    }

    private static string GetNodeFileName() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "node.exe" : "node";

    /// <summary>
    /// Validates every PATH shim candidate in order; the first layout mismatch does not stop the
    /// scan. Desktop npm-run-dev chains prepend a project-local <c>node_modules/.bin</c> whose shim
    /// shadows the global one, so both layouts are tried per candidate: npm global (shim next to
    /// <c>node_modules/&lt;scope&gt;/pi-coding-agent</c>) and project (<c>.bin/../&lt;scope&gt;/pi-coding-agent</c>).
    /// </summary>
    private static string? ResolveCliScriptFromShim()
    {
        foreach (var shim in FindAllOnPath("pi.cmd", "pi", "pi.ps1"))
        {
            var shimDirectory = Path.GetDirectoryName(shim);
            if (string.IsNullOrEmpty(shimDirectory))
                continue;

            var resolved = ResolveCliScriptFromPackageRoot(
                    Path.Combine(shimDirectory, "node_modules", "@earendil-works", "pi-coding-agent"))
                ?? ResolveCliScriptFromPackageRoot(
                    Path.Combine(shimDirectory, "..", "@earendil-works", "pi-coding-agent"));
            if (resolved is not null)
                return resolved;
        }

        return null;
    }

    /// <summary>
    /// Fallback probe: asks npm itself for the global node_modules root, then reuses the same
    /// package.json bin resolution as the shim path. Costs one ~1s sub-process call and only
    /// runs when the shim probe failed, so the happy path stays zero-overhead.
    /// </summary>
    private static string? ResolveCliScriptFromNpmRoot()
    {
        var globalRoot = NpmGlobalRootProbe is not null
            ? NpmGlobalRootProbe()
            : ProbeNpmGlobalRoot();
        if (string.IsNullOrEmpty(globalRoot) || !Directory.Exists(globalRoot))
            return null;

        return ResolveCliScriptFromPackageRoot(
            Path.Combine(globalRoot, "@earendil-works", "pi-coding-agent"));
    }

    /// <summary>Shared tail of both probes: package.json bin["pi"] → absolute entry script.</summary>
    private static string? ResolveCliScriptFromPackageRoot(string packageRoot)
    {
        var packageJsonPath = Path.Combine(packageRoot, "package.json");
        if (!File.Exists(packageJsonPath))
            return null;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            if (!document.RootElement.TryGetProperty("bin", out var bin) || bin.ValueKind != JsonValueKind.Object)
                return null;
            if (!bin.TryGetProperty("pi", out var entry) || entry.ValueKind != JsonValueKind.String)
                return null;

            return Path.GetFullPath(Path.Combine(packageRoot, entry.GetString()!));
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// StartInfo for the npm probe. Internal test seam: the Default IPC run child-process stdin
    /// contract (AGENTS.md) is asserted directly on this object without spawning npm.
    /// </summary>
    internal static System.Diagnostics.ProcessStartInfo CreateNpmProbeStartInfo()
    {
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        // Windows 走 cmd.exe /c：npm.cmd 是批处理，直接 spawn + 重定向必须 UseShellExecute=false；
        // UseShellExecute=true 时不重定向 stdout，ReadToEnd 会抛 InvalidOperationException。
        return new System.Diagnostics.ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "npm",
            Arguments = isWindows ? "/c npm root -g" : "root -g",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            // Default IPC run 子进程 stdin 契约（AGENTS.md）：绝不继承宿主 stdin——Default 策略的
            // 权限应答 reader 在 IPC 管道上停着同步阻塞 ReadFile，继承该管道读端的 node/npm 会卡死。
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
    }

    private static string? ProbeNpmGlobalRoot()
    {
        try
        {
            using var process = new System.Diagnostics.Process { StartInfo = CreateNpmProbeStartInfo() };
            process.Start();
            process.StandardInput.Close();                            // 立即给子进程 EOF
            _ = process.StandardError.ReadToEndAsync();               // 排空 stderr 防背压
            var readTask = process.StandardOutput.ReadToEndAsync();
            // 真超时：旧实现同步 ReadToEnd 无期限阻塞，WaitForExit(10s) 排在其后是死代码。
            // 有意比 LocalShellExecutor 从严：超时丢弃已收输出、整体返回 null——半截的
            // node_modules 路径比没有路径更危险，探测本就是 best-effort fallback。
            if (!readTask.Wait(10_000) || !process.WaitForExit(10_000))
            {
                // cmd.exe 包装下 Kill(true) 可能留 npm/node 孤儿（无 job object）——best-effort，探测失败可接受。
                try { process.Kill(true); } catch { /* best-effort cleanup */ }
                return null;
            }
            return readTask.Result.Trim();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or AggregateException)
        {
            return null;
        }
    }

    private static string? FindOnPath(string fileName)
        => PathProbe is not null ? PathProbe(fileName) : FindOnRealPath(fileName);

    /// <summary>
    /// Yields every PATH hit in order (per directory: the given file-name priority). Unlike
    /// <see cref="FindOnPath"/>, a candidate whose layout fails validation does not stop the scan.
    /// Under the <see cref="PathProbe"/> test seam, one hit per file name is yielded in priority order.
    /// </summary>
    private static IEnumerable<string> FindAllOnPath(params string[] fileNames)
    {
        if (PathProbe is not null)
        {
            foreach (var fileName in fileNames)
            {
                var hit = PathProbe(fileName);
                if (hit is not null)
                    yield return hit;
            }
            yield break;
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVariable))
            yield break;

        foreach (var directory in pathVariable.Split(
                     Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var fileName in fileNames)
            {
                var candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                    yield return candidate;
            }
        }
    }

    private static string? FindOnRealPath(string fileName)
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVariable))
            return null;

        foreach (var directory in pathVariable.Split(
                     Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}
