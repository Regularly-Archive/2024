# InsightaAI MCP OAuth live verification (local mock AS + RS, SQLite credential store).
# Tokens are asserted against ~/.insighta/insighta.db (mcp_oauth_credentials) — no plaintext files.
# Cleanup only deletes rows for the test server name; user data in the db is untouched.
# Usage: powershell -ExecutionPolicy Bypass -File tools/verify-mcp-oauth.ps1

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$cliDll = Join-Path $repoRoot 'src/InsightaAI.Agent.Cli/bin/Debug/net9.0/InsightaAI.Agent.Cli.dll'
$mockProj = Join-Path $repoRoot 'tools/oauth-mock/OAuthMockServer.csproj'
$queryDb = Join-Path $repoRoot 'tools/query-mcp-oauth-db.py'
$serverName = 'oauth-mock'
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

function Get-OAuthDbState {
    $json = & python $queryDb $serverName
    return ($json | ConvertFrom-Json)
}

function Remove-TestServerRows {
    & python $queryDb --clear $serverName | Out-Null
}

try {
    # Every destructive action lives inside try; finally always restores.
    Write-Step 'Backup user config and clear test-server rows'
    if (-not (Test-Path $cliDll)) { Write-Fail "CLI not built: $cliDll" }
    New-Item -ItemType Directory -Path $backup -Force | Out-Null
    $mcpConfig = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.agents/mcp.json'
    if (Test-Path $mcpConfig) { Copy-Item $mcpConfig (Join-Path $backup 'mcp.json') -Force }
    Remove-TestServerRows
    # Purge any leftover test server from a previous run so 'mcp add' starts clean.
    $purge = Invoke-Cli @('mcp', 'remove', $serverName)
    if ($purge.Code -ne 0) { Write-Host "no leftover test server (expected on first run)" -ForegroundColor DarkGray }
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

    Write-Step 'mcp add (zero auth params - auto negotiation)'
    $r = Invoke-Cli @('mcp', 'add', $serverName, '--transport', 'http',
        '--url', 'http://127.0.0.1:5402/mcp', '--oauth-scopes', 'mcp_all')
    if ($r.Code -ne 0) { Write-Fail "mcp add failed" }
    $config = Get-Content $mcpConfig -Raw | ConvertFrom-Json
    # auth 字段已移除（auto 协商缺省）：add 不再产生 auth 键，oauthScopes 保留。
    if ($null -ne $config.servers.$serverName.auth) { Write-Fail "auth field should not exist (removed)" }
    if ($config.servers.$serverName.oauthScopes -ne 'mcp_all') { Write-Fail "oauthScopes missing" }
    Write-Pass 'mcp.json persisted (no auth field, oauthScopes kept)'

    Write-Step 'mcp login (first: DCR + PKCE + token)'
    $r = Invoke-Cli @('mcp', 'login', $serverName, '--timeout', '60')
    if ($r.Code -ne 0 -or $r.Text -notmatch 'tools available') { Write-Fail "mcp login failed" }
    $state = Get-OAuthDbState
    if (-not $state.row) { Write-Fail "credential row not created in insighta.db" }
    if (-not $state.has_access -or -not $state.has_refresh) { Write-Fail "tokens missing in db" }
    if (-not $state.has_client) { Write-Fail "DCR client credentials not persisted" }
    if (-not $state.port) { Write-Fail "redirect_port not persisted" }
    Write-Pass "token + DCR state persisted in insighta.db (port $($state.port))"

    Write-Step 'No plaintext token files'
    $mcpDir = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.insighta/mcp'
    $leaked = @(Get-ChildItem $mcpDir -Directory -Filter "$serverName-*" -ErrorAction SilentlyContinue)
    if ($leaked.Count -gt 0) { Write-Fail "plaintext credential dir exists: $($leaked[0].FullName)" }
    Write-Pass 'no plaintext credential directories'

    Write-Step 'mcp login (second: reuse state)'
    $r = Invoke-Cli @('mcp', 'login', $serverName, '--timeout', '60')
    if ($r.Code -ne 0) { Write-Fail "second login failed" }
    Write-Pass 'second login succeeded (state reused)'

    Write-Step 'mcp login --json'
    $r = Invoke-Cli @('mcp', 'login', $serverName, '--json')
    if ($r.Code -ne 0 -or $r.Text.Trim() -ne ('{"ok":true,"server":"' + $serverName + '"}')) { Write-Fail "login --json shape" }
    Write-Pass 'login --json shape'

    Write-Step 'mcp list auth column (auto)'
    $r = Invoke-Cli @('mcp', 'list')
    if ($r.Code -ne 0 -or $r.Text -notmatch 'auto') { Write-Fail "mcp list failed" }
    Write-Pass 'mcp list shows auto'

    Write-Step 'mcp logout (tokens cleared, state kept)'
    $r = Invoke-Cli @('mcp', 'logout', $serverName)
    if ($r.Code -ne 0) { Write-Fail "mcp logout failed" }
    $state = Get-OAuthDbState
    if (-not $state.row) { Write-Fail "credential row should be kept after logout" }
    if ($state.has_access) { Write-Fail "access token still present after logout" }
    if (-not $state.has_client) { Write-Fail "DCR client state should be kept" }
    Write-Pass 'tokens cleared, DCR state kept'

    Write-Host "`nALL CHECKS PASSED" -ForegroundColor Green
}
finally {
    Write-Step 'Cleanup (restore user config, delete test-server rows)'
    if ($mockProc -and -not $mockProc.HasExited) {
        # Tree-kill: the mock RS child binds a fixed port; killing only the `dotnet run`
        # parent would orphan it and break the next run.
        taskkill /PID $mockProc.Id /T /F 2>$null | Out-Null
    }
    $mcpConfig = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.agents/mcp.json'
    if (Test-Path (Join-Path $backup 'mcp.json')) {
        # Backup exists: -Force overwrite restores the original; no delete-first window.
        Copy-Item (Join-Path $backup 'mcp.json') $mcpConfig -Force
    }
    elseif (Test-Path $mcpConfig) {
        # No backup means the config did not exist before this run; remove the test artifact.
        Remove-Item $mcpConfig -Force
    }
    try { Remove-TestServerRows } catch { Write-Host "WARN: cleanup rows failed: $_" -ForegroundColor Yellow }
    Write-Pass "user config restored; logs at $backup"
}
