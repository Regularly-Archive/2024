# OAuth Mock（InsightaAI MCP OAuth 实弹设施）

仅供本地验证 MCP OAuth 授权码 + PKCE 全链路，**不是单元测试夹具**。同进程跑两个逻辑角色：

| 角色 | 地址 | 职责 |
|------|------|------|
| Authorization Server (AS) | `http://127.0.0.1:5401` | DCR `/register`、自动授权 `/authorize`、`/token`、RFC 8414 metadata |
| Resource Server (RS) | `http://127.0.0.1:5402/mcp` | 最小 MCP over HTTP，Bearer 校验，`ping` 工具，RFC 9728 protected resource metadata |

仅监听 `127.0.0.1`。`/authorize` 自动放行（无人工点击），便于脚本化验证。

## 启动

```powershell
dotnet run --project tools/oauth-mock/OAuthMockServer.csproj
```

看到两行就绪日志即可：

```
[oauth-mock] AS  http://127.0.0.1:5401
[oauth-mock] RS  http://127.0.0.1:5402/mcp
```

## 配置 InsightaAI

```bash
insighta mcp add oauth-mock \
  --transport http \
  --url http://127.0.0.1:5402/mcp \
  --auth oauth \
  --oauth-scopes mcp_all
```

然后：

```bash
insighta mcp login oauth-mock --timeout 60
insighta mcp list
insighta mcp logout oauth-mock
```

## 协议路径（SDK 1.3.0 自动发现链）

1. `POST /mcp`（无 token）→ `401` + `WWW-Authenticate: Bearer resource_metadata="..."`
2. `GET /.well-known/oauth-protected-resource` → `authorization_servers: ["http://127.0.0.1:5401"]`
3. `GET /.well-known/oauth-authorization-server` → endpoints + `code_challenge_methods_supported: ["S256"]`
4. `POST /register` → DCR `client_id` / `client_secret`
5. `GET /authorize?code_challenge=...` → `302 redirect_uri?code=...&state=...`
6. `POST /token`（`code_verifier` 走 PKCE S256 校验）→ access/refresh token
7. 再用 Bearer token 调 `initialize` / `tools/list` / `tools/call`

## 验证脚本

```powershell
powershell -ExecutionPolicy Bypass -File tools/verify-mcp-oauth.ps1
```

脚本会备份/恢复 `~/.agents/mcp.json`，避免污染真实配置。
