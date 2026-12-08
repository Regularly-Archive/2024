# InsightaAI MCP OAuth live verification (local mock AS + RS).
# Usage: powershell -ExecutionPolicy Bypass -File tools/verify-mcp-oauth.ps1

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$cliDll = Join-Path $repoRoot 'src/InsightaAI.Agent.Cli/bin/Debug/net9.0/InsightaAI.Agent.Cli.dll'
$mockProj = Join-Path $repoRoot 'tools/oauth-mock/OAuthMockServer.csproj'
$homeDir = [Environment]::GetFolderPath('UserProfile')
$mcpDir = Join-Path $homeDir '.agents'
$mcpConfig = Join-Path $mcpDir 'mcp.json'
$oauthRoot = Join-Path $homeDir '.insighta/mcp'
$backup = Join-Path $env:TEMP "mcp-oauth-verify-backup-$([guid]::NewGuid().ToString('N'))"
$mockProc = $null

function Write-Step([string]$msg) { Write-Host "`n=== $msg ===" -ForegroundColor Cyan }
function Write-Pass([string]$msg) { Write-Host "PASS: $msg" -ForegroundColor Green }
function Write-Fail([string]$msg) { Write-Host "FAIL: $msg" -ForegroundColor Red; throw $msg }

function Invoke-Cli([string[]]$cliArgs) {
    $out = & dotnet $cliDll @cliArgs 2>&1
    $code = $LASTEXITCODE
    $text = ($out | Out-String)
    Write-Host $text
    return @{ Code = $code; Text = $text }
}

function Get-OAuthDir {
    # New identity-keyed directory: oauth-mock-<hash16>, meta carries server=oauth-mock.
    $dirs = @(Get-ChildItem $oauthRoot -Directory -Filter 'oauth-mock-*' -ErrorAction SilentlyContinue)
    if ($dirs.Count -eq 0) { return $null }
    return $dirs[0].FullName
}

try {
    # Every destructive action lives inside try; finally always restores.
    Write-Step 'Backup and isolate user config'
    if (-not (Test-Path $cliDll)) { Write-Fail "CLI not built: $cliDll" }
    New-Item -ItemType Directory -Path $backup -Force | Out-Null
    if (Test-Path $mcpConfig) { Copy-Item $mcpConfig (Join-Path $backup 'mcp.json') -Force }
    if (Test-Path $oauthRoot) { Copy-Item $oauthRoot (Join-Path $backup 'mcp') -Recurse -Force }
    if (Test-Path $mcpConfig) { Remove-Item $mcpConfig -Force }
    $preExisting = @(Get-ChildItem $oauthRoot -Directory -Filter 'oauth-mock-*' -ErrorAction SilentlyContinue)
    foreach ($d in $preExisting) { Remove-Item $d.FullName -Recurse -Force }
    Write-Pass "backup at $backup"

    Write-Step 'Start OAuth mock'
    $mockProc = Start-Process -FilePath 'dotnet' -ArgumentList @('run', '--project', $mockProj, '--no-build') `
        -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $backup 'mock.out.log') `
        -RedirectStandardError (Join-Path $backup 'mock.err.log')
    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Milliseconds 500
        $log = Get-Content (Join-Path $backup 'mock.out.log') -Raw -ErrorAction SilentlyContinue
        if ($log -match 'oauth-mock.*RS') { $ready = $true; break }
    }
    if (-not $ready) { Write-Fail "mock not ready" }
    Write-Pass 'mock ready'

    Write-Step 'mcp add --auth oauth'
    $r = Invoke-Cli @('mcp', 'add', 'oauth-mock', '--transport', 'http',
        '--url', 'http://127.0.0.1:5402/mcp', '--auth', 'oauth', '--oauth-scopes', 'mcp_all')
    if ($r.Code -ne 0) { Write-Fail "mcp add failed" }
    $config = Get-Content $mcpConfig -Raw | ConvertFrom-Json
    if ($config.servers.'oauth-mock'.auth -ne 'oauth') { Write-Fail "auth field missing" }
    if ($config.servers.'oauth-mock'.oauthScopes -ne 'mcp_all') { Write-Fail "oauthScopes missing" }
    Write-Pass 'mcp.json auth/oauthScopes persisted'

    Write-Step 'mcp login (first: DCR + PKCE + token)'
    $r = Invoke-Cli @('mcp', 'login', 'oauth-mock', '--timeout', '60')
    if ($r.Code -ne 0 -or $r.Text -notmatch 'tools available') { Write-Fail "mcp login failed" }
    $oauthDir = Get-OAuthDir
    if (-not $oauthDir) { Write-Fail "identity-keyed OAuth dir not found" }
    $tokenFile = Join-Path $oauthDir 'oauth-tokens.json'
    $metaFile = Join-Path $oauthDir 'oauth-meta.json'
    if (-not (Test-Path $tokenFile)) { Write-Fail "token file not created" }
    if (-not (Test-Path $metaFile)) { Write-Fail "meta file not created" }
    $tok = Get-Content $tokenFile -Raw | ConvertFrom-Json
    if (-not $tok.access_token -or -not $tok.refresh_token) { Write-Fail "tokens missing" }
    $meta = Get-Content $metaFile -Raw | ConvertFrom-Json
    if ($meta.server -ne 'oauth-mock' -or $meta.scope -ne 'global') { Write-Fail "meta identity fields missing" }
    Write-Pass "token stored at $oauthDir"

    Write-Step 'mcp login (second: reuse state)'
    $r = Invoke-Cli @('mcp', 'login', 'oauth-mock', '--timeout', '60')
    if ($r.Code -ne 0) { Write-Fail "second login failed" }
    Write-Pass 'second login succeeded (state reused)'

    Write-Step 'mcp login --json'
    $r = Invoke-Cli @('mcp', 'login', 'oauth-mock', '--json')
    if ($r.Code -ne 0 -or $r.Text.Trim() -ne '{"ok":true,"server":"oauth-mock"}') { Write-Fail "login --json shape" }
    Write-Pass 'login --json shape'

    Write-Step 'mcp list auth column'
    $r = Invoke-Cli @('mcp', 'list')
    if ($r.Code -ne 0 -or $r.Text -notmatch 'oauth') { Write-Fail "mcp list failed" }
    Write-Pass 'mcp list shows oauth'

    Write-Step 'mcp logout'
    $r = Invoke-Cli @('mcp', 'logout', 'oauth-mock')
    if ($r.Code -ne 0) { Write-Fail "mcp logout failed" }
    if (Test-Path $tokenFile) { Write-Fail "token file still exists after logout" }
    if (-not (Test-Path $metaFile)) { Write-Fail "meta file should be kept" }
    Write-Pass 'token cleared, meta kept'

    Write-Host "`nALL CHECKS PASSED" -ForegroundColor Green
}
finally {
    Write-Step 'Cleanup (restore user config)'
    if ($mockProc -and -not $mockProc.HasExited) {
        Stop-Process -Id $mockProc.Id -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $mcpConfig) { Remove-Item $mcpConfig -Force }
    $current = @(Get-ChildItem $oauthRoot -Directory -Filter 'oauth-mock-*' -ErrorAction SilentlyContinue)
    foreach ($d in $current) { Remove-Item $d.FullName -Recurse -Force }
    if (Test-Path (Join-Path $backup 'mcp.json')) {
        Copy-Item (Join-Path $backup 'mcp.json') $mcpConfig -Force
    }
    if (Test-Path (Join-Path $backup 'mcp')) {
        Copy-Item (Join-Path $backup 'mcp') (Join-Path $homeDir '.insighta') -Recurse -Force
    }
    Write-Pass "user config restored; logs at $backup"
}
