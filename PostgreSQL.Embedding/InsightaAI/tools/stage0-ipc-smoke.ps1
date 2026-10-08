# Stage 0 IPC smoke: run --permission-mode ipc basic verification.
#
# Lessons baked in (2026-10-04):
# - stdout/stderr are redirected to FILES (Start-Process), never pipes:
#   PS 5.1 Task.Run + ReadToEnd scriptblocks silently lose native output.
# - -NoNewWindow: same console semantics as the verified `none` mode test.
# - stdin = empty file => immediate EOF; fine for a no-tool task (no approvals).
# - Validation target: run.started JSONL appears on stdout with createdAt.

param([int]$TimeoutSec = 120)

$ErrorActionPreference = "Stop"
$root = "D:\Projects\2024\PostgreSQL.Embedding\InsightaAI"
$exe  = "$root\src\InsightaAI.Agent.Cli\bin\Debug\net9.0\InsightaAI.Agent.Cli.exe"

if (-not (Test-Path $exe)) { throw "exe not found: $exe (build first)" }

$work = Join-Path $env:TEMP ("ipc-smoke-" + (Get-Date -Format "HHmmss"))
New-Item -ItemType Directory -Path $work -Force | Out-Null
$outFile = Join-Path $work "stdout.jsonl"
$errFile = Join-Path $work "stderr.txt"
$inFile  = Join-Path $work "stdin-empty.txt"
Set-Content -Path $inFile -Value "" -NoNewline

$task = "Reply with exactly: IPC-SMOKE-OK"
$args = "run --permission-mode ipc `"$task`""
$sw = [System.Diagnostics.Stopwatch]::StartNew()

$proc = Start-Process -FilePath $exe `
    -ArgumentList $args `
    -WorkingDirectory $root `
    -NoNewWindow `
    -RedirectStandardOutput $outFile `
    -RedirectStandardError $errFile `
    -RedirectStandardInput $inFile `
    -PassThru

$exited = $proc.WaitForExit($TimeoutSec * 1000)
if (-not $exited) {
    Write-Output "TIMEOUT after ${TimeoutSec}s - killing"
    $proc.Kill()
    $proc.WaitForExit(5000) | Out-Null
}
$sw.Stop()

Write-Output ("exited={0} elapsed={1:N1}s exitCode={2}" -f $exited, $sw.Elapsed.TotalSeconds, $proc.ExitCode)

Write-Output "===== STDOUT ====="
$stdout = Get-Content $outFile -Encoding UTF8 -ErrorAction SilentlyContinue
if (-not $stdout) {
    Write-Output "(empty)"
} else {
    Write-Output ("total lines: " + @($stdout).Count)
    $first = @($stdout)[0]
    Write-Output ("  L1| " + $first.Substring(0, [Math]::Min(260, $first.Length)))
    try {
        $j = $first | ConvertFrom-Json
        Write-Output ("  parsed: type={0} createdAt={1} model={2}" -f $j.type, $j.createdAt, $j.model)
    } catch {
        Write-Output "  parsed: first line is NOT valid JSON"
    }
    $last = @($stdout)[-1]
    if (@($stdout).Count -gt 1) {
        Write-Output ("  LN| " + $last.Substring(0, [Math]::Min(260, $last.Length)))
    }
}

Write-Output "===== STDERR (tail 8) ====="
$stderrContent = Get-Content $errFile -Encoding UTF8 -ErrorAction SilentlyContinue
if (-not $stderrContent) {
    Write-Output "(empty)"
} else {
    $stderrContent | Select-Object -Last 8 | ForEach-Object {
        Write-Output ("  " + $_.Substring(0, [Math]::Min(220, $_.Length)))
    }
}

Write-Output "===== artifacts: $work ====="
