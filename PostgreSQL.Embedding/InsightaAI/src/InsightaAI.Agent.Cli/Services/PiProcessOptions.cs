using System.Runtime.InteropServices;
using System.Text.Json;

namespace InsightaAI.Agent.Cli.Services;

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
public static class PiProcessResolver
{
    public static (string NodeExecutable, string CliScript) Resolve(PiProcessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var nodeExecutable = options.NodeExecutablePath ?? FindOnPath(GetNodeFileName());
        if (nodeExecutable is null || !File.Exists(nodeExecutable))
            throw new InvalidOperationException(
                "pi subagent requires Node.js. Install Node or set PiProcessOptions.NodeExecutablePath explicitly.");

        var cliScript = options.PiCliScriptPath ?? ResolveCliScriptFromShim();
        if (cliScript is null || !File.Exists(cliScript))
            throw new InvalidOperationException(
                "pi subagent could not locate the pi CLI entry script. Install @earendil-works/pi-coding-agent " +
                "globally or set PiProcessOptions.PiCliScriptPath explicitly.");

        return (nodeExecutable, cliScript);
    }

    private static string GetNodeFileName() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "node.exe" : "node";

    /// <summary>
    /// Follows the npm global layout: a <c>pi</c> shim on PATH (pi.cmd / pi / pi.ps1) sits next to
    /// <c>node_modules/@earendil-works/pi-coding-agent</c>, whose package.json names the entry script.
    /// </summary>
    private static string? ResolveCliScriptFromShim()
    {
        var shim = FindOnPath("pi.cmd") ?? FindOnPath("pi") ?? FindOnPath("pi.ps1");
        if (shim is null)
            return null;

        var shimDirectory = Path.GetDirectoryName(shim);
        if (string.IsNullOrEmpty(shimDirectory))
            return null;

        var packageRoot = Path.Combine(
            shimDirectory, "node_modules", "@earendil-works", "pi-coding-agent");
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

    private static string? FindOnPath(string fileName)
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
