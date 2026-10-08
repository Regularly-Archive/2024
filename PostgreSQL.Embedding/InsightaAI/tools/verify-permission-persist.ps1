# One-off live verification: AllowAlways persists to session permissions.json and
# a resumed run on the same session skips permission.request entirely.
# Host integration reality: run #1 has no --session (system-generated id is taken
# from run.started); run #2 resumes with that id.
$ErrorActionPreference = "Stop"
$root = "D:\Projects\2024\PostgreSQL.Embedding\InsightaAI"
$exe  = "$root\src\InsightaAI.Agent.Cli\bin\Debug\net9.0\InsightaAI.Agent.Cli.exe"

$src = @'
using System;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

public static class IpcPersistHarness
{
    public static string Run(string exe, string args, string workDir, string decision, int timeoutSec,
                             out int exitCode, out int requestsSeen, out string sessionId)
    {
        requestsSeen = 0;
        sessionId = null;
        StringBuilder transcript = new StringBuilder();
        ProcessStartInfo psi = new ProcessStartInfo();
        psi.FileName = exe;
        psi.Arguments = args;
        psi.WorkingDirectory = workDir;
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;
        psi.CreateNoWindow = true;

        var p = Process.Start(psi);
        System.Threading.Timer killTimer = new System.Threading.Timer(
            delegate { try { if (!p.HasExited) { p.Kill(); } } catch (Exception) { } },
            null, timeoutSec * 1000, -1);
        try
        {
            string line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                transcript.AppendLine(line);
                if (line.IndexOf("\"type\":\"run.started\"", StringComparison.Ordinal) >= 0)
                {
                    Match sm = Regex.Match(line, "\"sessionId\":\"([^\"]+)\"");
                    if (sm.Success) { sessionId = sm.Groups[1].Value; }
                }
                if (line.IndexOf("\"type\":\"permission.request\"", StringComparison.Ordinal) >= 0)
                {
                    requestsSeen++;
                    Match m = Regex.Match(line, "\"id\":\"([0-9a-f]{32})\"");
                    if (m.Success)
                    {
                        string response = "{\"type\":\"permission.response\",\"id\":\""
                            + m.Groups[1].Value + "\",\"decision\":\"" + decision + "\"}";
                        p.StandardInput.WriteLine(response);
                        p.StandardInput.Flush();
                    }
                }
                if (line.IndexOf("\"type\":\"run.completed\"", StringComparison.Ordinal) >= 0)
                {
                    break;
                }
            }
            p.WaitForExit(5000);
            exitCode = p.HasExited ? p.ExitCode : -999;
        }
        finally
        {
            try { if (!p.HasExited) { p.Kill(); } } catch (Exception) { }
            killTimer.Dispose();
            p.Dispose();
        }
        return transcript.ToString();
    }
}
'@

Add-Type -TypeDefinition $src -Language CSharp

$exit1 = 0; $exit2 = 0; $req1 = 0; $req2 = 0; $sid1 = $null; $sid2 = $null

# ---- Run 1: fresh session (no --session), answer allowAlways ----
$task1 = "Use the bash tool to run exactly this command: echo PERSIST-RUN-ONE. Then report the output."
$args1 = "run --permission-mode ipc `"$task1`""
$t1 = [IpcPersistHarness]::Run($exe, $args1, $root, "allowAlways", 180, [ref]$exit1, [ref]$req1, [ref]$sid1)

Write-Output ("run1: exit={0} permissionRequests={1} sessionId={2}" -f $exit1, $req1, $sid1)

# ---- persist check ----
$persistOk = $false
if ($sid1 -and (Test-Path "$env:USERPROFILE\.insighta\sessions\$sid1\permissions.json")) {
    $json = Get-Content "$env:USERPROFILE\.insighta\sessions\$sid1\permissions.json" -Raw | ConvertFrom-Json
    $persistOk = ($json.alwaysAllowed -contains "bash")
    Write-Output ("  permissions.json: alwaysAllowed=[{0}]" -f ($json.alwaysAllowed -join ", "))
} else {
    Write-Output "  permissions.json MISSING"
}
$mark1 = if ($persistOk) { "PASS" } else { "FAIL" }
Write-Output "  [$mark1] allowAlways persisted for bash"

# ---- Run 2: resume same session -> zero permission.request, bash still executes ----
$task2 = "Use the bash tool to run exactly this command: echo PERSIST-RUN-TWO. Then report the output."
$args2 = "run --permission-mode ipc --session $sid1 `"$task2`""
$t2 = [IpcPersistHarness]::Run($exe, $args2, $root, "allowAlways", 180, [ref]$exit2, [ref]$req2, [ref]$sid2)

Write-Output ("run2: exit={0} permissionRequests={1} sessionId={2}" -f $exit2, $req2, $sid2)
$noRequest = ($req2 -eq 0)
$mark2 = if ($noRequest) { "PASS" } else { "FAIL" }
Write-Output "  [$mark2] resumed run skips permission.request"
$executed = ($t2 -match 'PERSIST-RUN-TWO')
$mark3 = if ($executed) { "PASS" } else { "FAIL" }
Write-Output "  [$mark3] bash actually executed in run2"

$allPass = $persistOk -and $noRequest -and $executed -and ($exit1 -eq 0) -and ($exit2 -eq 0) -and ($sid2 -eq $sid1)
Write-Output ("RESULT: " + $(if ($allPass) { "ALL PASS" } else { "FAILED" }))
