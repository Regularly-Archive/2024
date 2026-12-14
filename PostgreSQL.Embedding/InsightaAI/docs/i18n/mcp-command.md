# McpCommand i18n resource checklist

> Source: `src/InsightaAI.Agent.Cli/Commands/McpCommand.cs` -> `CliStrings.resx` / `CliStrings.zh-CN.resx`
>
> Regenerated from `CliStrings.resx` + `CliStrings.zh-CN.resx` (2026-12-09). Previous English-only version came from a mixed-encoding corrupt file; resx is the authoritative source.
>
> All user-visible strings must come from `CliStrings`; no hardcoded literals.

## Commands & options

| Key | EN | 中文 |
|-----|----|------|
| McpDescription | Manage MCP server configuration | 管理 MCP 服务器配置 |
| McpListDescription | List MCP servers | 列出 MCP 服务器 |
| McpAddDescription | Add an MCP server | 添加 MCP 服务器 |
| McpUpdateDescription | Update an MCP server (partial update: unspecified fields keep current values) | 更新 MCP 服务器（部分更新：未指定的字段保持原值） |
| McpRemoveDescription | Remove an MCP server | 移除 MCP 服务器 |
| McpTestDescription | Test MCP server connectivity (initialize handshake) and report its capability domains | 测试 MCP 服务器连通性（initialize 握手）并报告其能力域 |
| McpLoginDescription | Authorize an OAuth MCP server via browser (loopback callback). | 通过浏览器授权 OAuth MCP 服务（loopback 回调）。 |
| McpLogoutDescription | Clear locally stored OAuth tokens for an MCP server (no server-side revoke). | 清除 MCP 服务本地保存的 OAuth token（不吊销服务端）。 |
| McpNameArgumentDescription | Server name | 服务器名称 |
| McpTransportOptionDescription | Transport: stdio or http | 传输方式：stdio 或 http |
| McpCommandOptionDescription | Executable path for stdio transport | stdio 模式的可执行文件路径 |
| McpArgsOptionDescription | Command-line arguments | 命令行参数 |
| McpUrlOptionDescription | Endpoint URL for http transport | http 模式的端点 URL |
| McpDescriptionOptionDescription | Server description | 服务器描述 |
| McpEnvOptionDescription | Environment variable KEY=VALUE (repeatable) | 环境变量 KEY=VALUE（可重复） |
| McpHeaderOptionDescription | HTTP header KEY=VALUE (repeatable; http transport only) | HTTP 请求头 KEY=VALUE（可重复；仅 http 模式） |
| McpForceOptionDescription | Overwrite the existing server without confirmation | 重名时直接覆盖，不询问 |
| McpOauthScopesOptionDescription | OAuth scopes (repeatable, e.g. --oauth-scopes mcp_all). Omit to use server-advertised scopes. | OAuth scope（可重复，如 --oauth-scopes mcp_all）。省略则使用服务器声明的 scope。 |
| McpClearOauthScopesOptionDescription | Clear OAuth scopes. | 清除 OAuth scope。 |

Shared keys (not `Mcp*`-prefixed, live in the same resx files):
`ScopeOptionDescription` / `ScopeOptionDescriptionWithDefault` (`--scope`),
`CommonJsonOptionDescription` (`--json`), `McpTestTimeoutOptionDescription`
(`--timeout`, shared with `mcp test`).

## Runtime messages

| Key | EN | 中文 |
|-----|----|------|
| McpListEmpty | No MCP servers configured | 没有配置 MCP 服务器 |
| McpListFieldName | Name | 名称 |
| McpListFieldTransport | Transport | 传输方式 |
| McpListFieldEndpoint | Endpoint / Command | 端点 / 命令 |
| McpListFieldDescription | Description | 描述 |
| McpOverwritePromptFormat | MCP server '{0}' already exists. Overwrite it? | MCP 服务器“{0}”已存在，是否覆盖？ |
| McpHttpUrlRequired | http transport requires --url | http 模式需要指定 --url |
| McpStdioCommandRequired | stdio transport requires --command | stdio 模式需要指定 --command |
| McpAddedFormat | MCP server '{0}' added to {1} scope | MCP 服务器“{0}”已添加到{1}范围 |
| McpRemovedFormat | MCP server removed from {0} scope: {1} | 已从{0}范围移除 MCP 服务器：{1} |
| McpNotFoundFormat | MCP server not found: {0} | 未找到 MCP 服务器：{0} |
| McpEnabledOptionDescription | Enable (true) or disable (false) the server | 启用（true）或禁用（false）该服务器 |
| McpClearEnvOptionDescription | Remove all environment variables | 清空全部环境变量 |
| McpClearHeaderOptionDescription | Remove all HTTP headers | 清空全部 HTTP 请求头 |
| McpServerExistsNonInteractiveFormat | MCP server '{0}' already exists (use --force to overwrite) | MCP 服务器“{0}”已存在（使用 --force 覆盖） |
| McpUpdatedFormat | MCP server '{0}' updated in {1} scope | 已更新{1}范围的 MCP 服务器：{0} |
| McpStdioHeaderIgnored | Headers apply to http transport only; ignored for stdio | 请求头仅 http 模式生效，stdio 模式已忽略 |
| McpListDisabledTag | (disabled) | （已禁用） |
| McpInvalidTransport | Invalid --transport '{0}' (expected stdio or http) | --transport 值“{0}”无效（仅支持 stdio 或 http） |
| McpInvalidKeyValuePairFormat | Invalid {0} entry '{1}': expected KEY=VALUE | {0} 条目“{1}”格式无效，应为 KEY=VALUE |
| McpTestTimeoutOptionDescription | Timeout in seconds (default 15) | 超时秒数（默认 15） |
| McpTestOkFormat | MCP server '{0}' connected ({1}) | MCP 服务器“{0}”连接成功（{1}） |
| McpTestCapabilitiesFormat | Capabilities: {0} | 能力：{0} |
| McpTestTimeoutFormat | Connection timed out after {1}s: {0} | 连接超时（{1} 秒）：{0} |
| McpTestFailedFormat | Connection failed: {0} — {1} | 连接失败：{0} — {1} |
| McpTestTimeoutInvalid | --timeout must be a positive integer | --timeout 必须为正整数 |
| McpLoginTimeoutOptionDescription | Authorization wait timeout in seconds (default: 180). | 授权等待超时秒数（默认 180）。 |
| McpAuthStdioInvalid | The oauthScopes field only applies to http transport. | oauthScopes 仅支持 http 传输。 |
| McpStdioScopesIgnored | Cleared oauthScopes: it only applies to http transport. | 已清除 oauthScopes：仅 http 传输支持。 |
| McpSwitchedToStdioCleared | Switched to stdio: cleared http-only fields (endpoint, headers, oauthScopes). | 已切换到 stdio：清除 http 专属字段（endpoint、headers、oauthScopes）。 |
| McpSwitchedToHttpCleared | Switched to http: cleared stdio-only fields (command, args, env). | 已切换到 http：清除 stdio 专属字段（command、args、env）。 |
| McpNotOAuth | Server '{0}' does not use OAuth (stdio transport); nothing to log in or out. | 服务 '{0}' 未使用 OAuth（stdio 传输），无需登录/登出。 |
| McpLoginStartingFormat | Verifying MCP server '{0}' authorization (browser opens only if required)... | 正在验证 MCP 服务 '{0}' 的授权（仅在需要时打开浏览器）... |
| McpLoginSuccessFormat | Authorization succeeded for '{0}' ({1} tools available). | 服务 '{0}' 授权成功（可用 {1} 个工具）。 |
| McpLoginFailedFormat | Authorization failed for '{0}': {1} | 服务 '{0}' 授权失败：{1} |
| McpLogoutSuccessFormat | Cleared local tokens for '{0}'. | 已清除 '{0}' 的本地 token。 |
| McpLogoutNoTokenFormat | No local tokens found for '{0}'. | 未找到 '{0}' 的本地 token。 |
| McpListFieldAuth | Auth | 认证 |
| McpListAuthAuto | auto | auto |
| McpListAuthNone | - | - |

NOTE: keys declared in this checklist but absent from resx: McpTimeoutOptionDescription, McpJsonOptionDescription, ScopeOptionDescription, ScopeOptionDescriptionWithDefault
