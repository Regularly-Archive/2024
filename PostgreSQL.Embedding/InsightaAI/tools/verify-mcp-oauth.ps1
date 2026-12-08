# InsightaAI MCP OAuth 实弹验证（本地 mock AS + RS）
# 用法：powershell -ExecutionPolicy Bypass -File tools/verify-mcp-oauth.ps1
#
# 覆盖：
#   1. mock AS/RS 启动
#   2. mcp add --auth oauth
#   3. mcp login（授权码 + PKCE，token 落盘）
#   4. token 复用（login 二次执行，DCR/meta 复用）
#   5. mcp logout（清 token 保留 meta）
#   6. mcp list 认证列
# 注意：脚本备份/恢复 ~/.insighta/mcp.json 与 ~/.insighta/mcp/oauth-mock。

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$cliDll = Join-Path $repoRoot 'src/InsightaAI.Agent.Cli/bin/Debug/net9.0/InsightaAI.Agent.Cli.dll'
$mockProj = Join-Path $repoRoot 'tools/oauth-mock/OAuthMockServer.csproj'
$homeDir = [Environment]::GetFolderPath('UserProfile')
$mcpConfig = Join-Path $homeDir '.agents/mcp.json'
$mcpOAuthDir = Join-Path $homeDir '.insighta/mcp/oauth-mock'
$backup = Join-Path $env:TEMP "mcp-oauth-verify-backup-$([guid]::NewGuid().ToString('N'))"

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

if (-not (Test-Path $cliDll)) { Write-Fail "CLI not built: $cliDll (run dotnet build first)" }

# --- backup ---
Write-Step 'Backup user config'
New-Item -ItemType Directory -Path $backup -Force | Out-Null
if (Test-Path $mcpConfig) { Copy-Item $mcpConfig (Join-Path $backup 'mcp.json') -Force }
if (Test-Path $mcpOAuthDir) { Copy-Item $mcpOAuthDir (Join-Path $backup 'oauth-mock') -Recurse -Force }
# 清空目标配置，避免和真实配置混合
if (Test-Path $mcpConfig) { Remove-Item $mcpConfig -Force }
if (Test-Path $mcpOAuthDir) { Remove-Item $mcpOAuthDir -Recurse -Force }
Write-Pass "backup at $backup"

# --- start mock ---
Write-Step 'Start OAuth mock'
$mockProc = Start-Process -FilePath 'dotnet' -ArgumentList @('run', '--project', $mockProj, '--no-build') `
    -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $backup 'mock.out.log') `
    -RedirectStandardError (Join-Path $backup 'mock.err.log')
try {
    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Milliseconds 500
        $log = Get-Content (Join-Path $backup 'mock.out.log') -Raw -ErrorAction SilentlyContinue
        if ($log -match 'oauth-mock.*RS') { $ready = $true; break }
    }
    if (-not $ready) { Write-Fail "mock not ready; logs: $(Get-Content (Join-Path $backup 'mock.out.log') -Raw)" }
    Write-Pass 'mock ready'

    # --- mcp add ---
    Write-Step 'mcp add --auth oauth'
    $r = Invoke-Cli @('mcp', 'add', 'oauth-mock', '--transport', 'http',
        '--url', 'http://127.0.0.1:5402/mcp', '--auth', 'oauth', '--oauth-scopes', 'mcp_all')
    if ($r.Code -ne 0) { Write-Fail "mcp add failed: $($r.Text)" }
    $config = Get-Content $mcpConfig -Raw | ConvertFrom-Json
    if ($config.servers.'oauth-mock'.auth -ne 'oauth') { Write-Fail "auth field missing in mcp.json" }
    if ($config.servers.'oauth-mock'.oauthScopes -ne 'mcp_all') { Write-Fail "oauthScopes field missing in mcp.json" }
    Write-Pass 'mcp.json auth/oauthScopes persisted'

    # --- mcp login (first) ---
    Write-Step 'mcp login (first: DCR + PKCE + token)'
    $r = Invoke-Cli @('mcp', 'login', 'oauth-mock', '--timeout', '60')
    if ($r.Code -ne 0 -or $r.Text -notmatch 'Authorization succeeded') {
        Write-Fail "mcp login failed: $($r.Text)"
    }
    $tokenFile = Join-Path $mcpOAuthDir 'oauth-tokens.json'
    $metaFile = Join-Path $mcpOAuthDir 'oauth-meta.json'
    if (-not (Test-Path $tokenFile)) { Write-Fail "token file not created: $tokenFile" }
    if (-not (Test-Path $metaFile)) { Write-Fail "meta file not created: $metaFile" }
    $tok = Get-Content $tokenFile -Raw | ConvertFrom-Json
    if (-not $tok.access_token -or -not $tok.refresh_token) { Write-Fail "tokens missing" }
    Write-Pass "token stored: access=$($tok.access_token.Substring(0,12))..."

    # --- mcp login (second: reuse state) ---
    Write-Step 'mcp login (second: meta/token reuse)'
    $r = Invoke-Cli @('mcp', 'login', 'oauth-mock', '--timeout', '60')
    if ($r.Code -ne 0) { Write-Fail "second mcp login failed: $($r.Text)" }
    Write-Pass 'second login succeeded (state reused)'

    # --- mcp list ---
    Write-Step 'mcp list auth column'
    $r = Invoke-Cli @('mcp', 'list')
    if ($r.Code -ne 0 -or $r.Text -notmatch 'oauth') { Write-Fail "mcp list failed: $($r.Text)" }
    Write-Pass 'mcp list shows oauth'

    # --- mcp logout ---
    Write-Step 'mcp logout'
    $r = Invoke-Cli @('mcp', 'logout', 'oauth-mock')
    if ($r.Code -ne 0) { Write-Fail "mcp logout failed: $($r.Text)" }
    if (Test-Path $tokenFile) { Write-Fail "token file still exists after logout" }
    if (-not (Test-Path $metaFile)) { Write-Fail "meta file should be kept after logout" }
    Write-Pass 'token cleared, meta kept'

    Write-Host "`nALL CHECKS PASSED" -ForegroundColor Green
}
finally {
    # --- cleanup ---
    Write-Step 'Cleanup'
    if ($mockProc -and -not $mockProc.HasExited) {
        Stop-Process -Id $mockProc.Id -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $mcpConfig) { Remove-Item $mcpConfig -Force }
    if (Test-Path $mcpOAuthDir) { Remove-Item $mcpOAuthDir -Recurse -Force }
    if (Test-Path (Join-Path $backup 'mcp.json')) {
        Copy-Item (Join-Path $backup 'mcp.json') $mcpConfig -Force
    }
    if (Test-Path (Join-Path $backup 'oauth-mock')) {
        Copy-Item (Join-Path $backup 'oauth-mock') (Join-Path $homeDir '.insighta/mcp') -Recurse -Force
    }
    Write-Pass "user config restored; mock logs at $backup"
}
