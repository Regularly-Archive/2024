# InsightaAI Agent CLI - Lint gate (dotnet format)
# Usage:
#   .\lint-insighta.ps1                        # Gate mode: verify formatting, non-zero exit on issues
#   .\lint-insighta.ps1 -Fix                   # Fix mode: apply formatting fixes in place
#   .\lint-insighta.ps1 -Include src/InsightaAI.Agent   # Scope to specific paths (fast iteration)
#
# Workflow: after code changes run unit tests + this script.
# Gate checks: whitespace/ENDOFLINE formatting + warning-severity analyzers (xUnit rules etc.).
# Style suggestions (IDE0xxx/CAxxxx info tier) are advisory and do NOT fail the gate.
#
# Why not linthis: linthis wraps dotnet format per file (~35s/file on this repo,
# hours for 487 files); invoking dotnet format on the solution checks everything
# in one workspace load. linthis remains installed for multi-language projects.

param(
    [switch]$Fix,
    [string[]]$Include
)

$ErrorActionPreference = "Stop"
$solutionPath = Join-Path $PSScriptRoot "InsightaAI.sln"

$dotnetArgs = @("format", $solutionPath)
if ($Include -and $Include.Count -gt 0) {
    foreach ($path in $Include) {
        $dotnetArgs += @("--include", $path)
    }
}
if (-not $Fix) {
    $dotnetArgs += "--verify-no-changes"
}

Write-Host "dotnet $($dotnetArgs -join ' ')"
& dotnet @dotnetArgs
exit $LASTEXITCODE
