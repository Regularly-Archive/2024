# Stage 0 IPC roundtrip v2: approval loop via inline C# harness (Add-Type).
#
# Why C#: PS 5.1 cannot reliably read child-process pipes (B1 experiment:
# main-thread ReadLine returned 0 lines in 90s while file redirection worked).
# The harness below is plain .NET - Process pipes are textbook-reliable there.
# PS only compiles/calls it and asserts on the returned transcript.
#
# Protocol (IpcPermissionHook.cs / RunJsonlWriter.cs):
#   stdout  {"type":"permission.request","id":"<32hex>","tool":"bash","arguments":"..."}
#   stdin   {"type":"permission.response","id":"<id>","decision":"allow"}

$ErrorActionPreference = "Stop"
$root = "D:\Projects\2024\PostgreSQL.Embedding\InsightaAI"
$exe  = "$root\src\InsightaAI.Agent.Cli\bin\Debug\net9.0\InsightaAI.Agent.Cli.exe"
if (-not (Test-Path $exe)) { throw "exe not found: $exe (build first)" }

$src = @'
using System;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

public static class IpcHarness
{
    public static string Run(string exe, string args, string workDir, int timeoutSec,
                             out int exitCode, out string stderr, out double elapsedSec, out int approvalsSent)
    {
        approvalsSent = 0;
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

        Stopwatch sw = Stopwatch.StartNew();
        Process p = Process.Start(psi);
        try
        {
            // Watchdog: kill the child on timeout so the blocking ReadLine unblocks.
            using (new Timer(delegate { try { if (!p.HasExited) { p.Kill(); } } catch (Exception) { } },
                             null, timeoutSec * 1000, -1))
            {
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    transcript.AppendLine(line);
                    if (line.IndexOf("\"type\":\"permission.request\"", StringComparison.Ordinal) >= 0)
                    {
                        Match m = Regex.Match(line, "\"id\":\"([0-9a-f]{32})\"");
                        if (m.Success)
                        {
                            string response = "{\"type\":\"permission.response\",\"id\":\""
                                + m.Groups[1].Value + "\",\"decision\":\"allow\"}";
                            p.StandardInput.WriteLine(response);
                            p.StandardInput.Flush();
                            approvalsSent++;
                        }
                    }
                    if (line.IndexOf("\"type\":\"run.completed\"", StringComparison.Ordinal) >= 0)
                    {
                        break;
                    }
                }
            }
            p.WaitForExit(5000);
            stderr = p.StandardError.ReadToEnd();
            exitCode = p.HasExited ? p.ExitCode : -999;
        }
        finally
        {
            try { if (!p.HasExited) { p.Kill(); } } catch (Exception) { }
            p.Dispose();
        }
        sw.Stop();
        elapsedSec = sw.Elapsed.TotalSeconds;
        return transcript.ToString();
    }
}
'@

Add-Type -TypeDefinition $src -Language CSharp

$task = "Use the bash tool to run exactly this command: echo ROUNDTRIP-OK. Then report the command output verbatim in your reply."
$argStr = "run --permission-mode ipc `"$task`""

$work = Join-Path $env:TEMP ("ipc-rt-" + (Get-Date -Format "HHmmss"))
New-Item -ItemType Directory -Path $work -Force | Out-Null

$exitCode = 0; $stderrText = ""; $elapsed = 0.0; $approvals = 0
$transcript = [IpcHarness]::Run($exe, $argStr, $root, 180, [ref]$exitCode, [ref]$stderrText, [ref]$elapsed, [ref]$approvals)

Set-Content -Path (Join-Path $work "transcript.jsonl") -Value $transcript -Encoding UTF8

Write-Output ("elapsed={0:N1}s exitCode={1} transcriptLines={2} approvalsSent={3}" -f $elapsed, $exitCode, @($transcript -split "`n").Count, $approvals)

# ---- verification ----
$allText = $transcript
$checks = [ordered]@{
    "run.started present"        = ($allText -match '"type":"run.started"')
    "createdAt present"          = ($allText -match '"createdAt":"[^"]+"')
    "permission.request >=1"     = ([regex]::Matches($allText, '"type":"permission.request"').Count -ge 1)
    "approval response sent"     = ($approvals -ge 1)
    "bash output ROUNDTRIP-OK"   = ($allText -match 'ROUNDTRIP-OK')
    "run.completed present"      = ($allText -match '"type":"run.completed"')
    "completed status"           = ($allText -match '"status":"completed"')
}
$failed = 0
foreach ($k in $checks.Keys) {
    $mark = if ($checks[$k]) { "PASS" } else { "FAIL"; $failed++ }
    Write-Output ("  [{0}] {1}" -f $mark, $k)
}
Write-Output ("RESULT: " + $(if ($failed -eq 0) { "ALL PASS" } else { "$failed FAILED" }))

Write-Output "===== STDERR ====="
if ([string]::IsNullOrWhiteSpace($stderrText)) { Write-Output "(empty)" }
else { $stderrText -split "`r?`n" | Select-Object -Last 8 | ForEach-Object { Write-Output ("  " + $_.Substring(0, [Math]::Min(220, $_.Length))) } }
Write-Output "===== transcript: $work\transcript.jsonl ====="
