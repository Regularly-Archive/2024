# MCP OAuth 认证支持设计（阶段跟进）

> 状态：**已实施**（2026-12-08 落地，分支 fix/mcp-oauth-review-findings 合入 research/desktop-ui；落地差异见 §6）
> 日期：2026-12-01（设计）/ 2026-12-08（实施收尾）
> 前置调研：`D:\test\mcp-oauth-probe\`（探测脚本 + demo）

## 1. 背景

当前 MCP HTTP 模式仅支持静态 `Headers`（API key / Bearer token），`McpServerConfig` 无认证方式字段。接入 Datadog remote MCP（`https://mcp.datadoghq.com/v1/mcp`）暴露了 OAuth 场景缺口。C# MCP SDK（`ModelContextProtocol 1.3.0`）已内置完整 OAuth 客户端，框架只需接线。

## 2. 实弹验证结论（demo 已跑通）

### 2.1 Datadog OAuth 形态

| 项 | 值 |
|---|---|
| MCP 端点 | `https://mcp.datadoghq.com/v1/mcp`（Streamable HTTP） |
| 发现链 | `/.well-known/oauth-protected-resource` + `oauth-authorization-server`（根路径，均 200） |
| OAuth 版本 | 2.1，`pkce_required: true`，仅 S256（与 SDK 强制校验匹配） |
| DCR | `registration_endpoint` 裸 POST 即 201，无需预授权/后台建 app |
| Grant | authorization_code + refresh_token；`token_endpoint_auth_methods: none`（纯公共客户端） |
| Scope | `mcp_all`（单 scope） |
| Resource 参数 | 授权 URL 带 `resource=https://mcp.datadoghq.com/v1/mcp`，Datadog 接受 |

**已知小缺口**：`/v1/mcp` 的 401 不带 `WWW-Authenticate` 头。SDK 1.3.0 回退到根路径 well-known 发现，实测可工作（demo 全链路通过）。

### 2.2 Demo 验证结果

- 首跑：DCR → PKCE 授权 URL → 浏览器确认 → loopback 回调收 code → token 交换 → `tools/list` 返回 **38 个工具**（约 27s，含人工浏览器确认）
- 二跑：`JsonFileTokenCache` 命中 → **零浏览器交互直连**（约 2.5s）
- refresh_token 已落盘，token 过期后 SDK 自动刷新

### 2.3 SDK 1.3.0 API 事实（文档与实际签名不一致，以实测为准）

1. `AuthorizationRedirectDelegate` 签名：`(Uri authorizationUri, Uri redirectUri, CancellationToken ct) => Task<string?>` —— **返回授权码**；loopback 监听与 code 捕获完全是客户端职责，SDK 不代劳。
2. `ITokenCache`：`ValueTask` 签名（`StoreTokensAsync(TokenContainer, ct)` / `GetTokensAsync(ct)`）。
3. `TokenContainer`：过期时间 = `ObtainedAt` + `ExpiresIn`（无 `AccessTokenExpiration` 属性）；`TokenType`、`ObtainedAt` 为 required 成员。
4. 不填 `ClientId` 时 SDK 自动走 DCR；`ResponseDelegate` 可回存 client 凭据（若 AS 不支持匿名注册需复用 client_id）。

### 2.4 Demo 关键代码

完整 demo 在 `D:\test\mcp-oauth-probe\demo\`（临时目录）。核心装配与缓存实现如下，框架实施可直接参考。

传输与 OAuth 装配（`Program.cs`）：

```csharp
var transport = new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = new Uri("https://mcp.datadoghq.com/v1/mcp"),
    OAuth = new ClientOAuthOptions
    {
        RedirectUri = new Uri("http://localhost:57931/callback"),
        Scopes = ["mcp_all"],
        TokenCache = tokenCache,
        // SDK 只负责给出授权 URL 并取回返回值；浏览器打开与 loopback 收 code 全在客户端侧
        AuthorizationRedirectDelegate = async (authorizationUri, callbackRedirectUri, ct) =>
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = authorizationUri.ToString(),
                UseShellExecute = true,
            });
            // codeReceived 由独立 HttpListener 在收到 ?code=... 回调时 SetResult
            return await codeReceived.Task;
        },
    },
});

await using var client = await McpClient.CreateAsync(transport);
var tools = await client.ListToolsAsync();
```

Loopback 回调监听（demo 片段）：

```csharp
var codeReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
using var listener = new HttpListener();
listener.Prefixes.Add($"http://localhost:{port}/callback/");
listener.Start();
_ = Task.Run(async () =>
{
    var ctx = await listener.GetContextAsync();
    var authCode = ctx.Request.QueryString["code"];   // 成功回调
    var error = ctx.Request.QueryString["error"];     // 用户拒绝等
    // 回一个"授权完成"静态页后关闭响应
    if (authCode != null) codeReceived.SetResult(authCode);
    else codeReceived.SetException(new Exception($"auth error: {error}"));
});
```

文件版 `ITokenCache`（框架 `FileTokenCache` 原型）：

```csharp
internal class JsonFileTokenCache(string filePath) : ITokenCache
{
    private sealed class Payload
    {
        public string? AccessToken { get; set; }
        public string? RefreshToken { get; set; }
        public long ExpiresAtUnix { get; set; }
    }

    public async ValueTask StoreTokensAsync(TokenContainer container, CancellationToken ct)
    {
        var payload = new Payload
        {
            AccessToken = container.AccessToken,
            RefreshToken = container.RefreshToken,
            ExpiresAtUnix = (container.ObtainedAt + TimeSpan.FromSeconds(container.ExpiresIn ?? 0)).ToUnixTimeSeconds(),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllTextAsync(filePath, JsonSerializer.Serialize(payload), ct);
    }

    public async ValueTask<TokenContainer?> GetTokensAsync(CancellationToken ct)
    {
        if (!File.Exists(filePath)) return null;
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(await File.ReadAllTextAsync(filePath, ct));
            if (payload?.AccessToken is null) return null;
            return new TokenContainer
            {
                TokenType = "Bearer",
                AccessToken = payload.AccessToken,
                RefreshToken = payload.RefreshToken,
                ObtainedAt = DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAtUnix) - TimeSpan.FromSeconds(3600),
                ExpiresIn = 3600,
            };
        }
        catch
        {
            return null; // corrupt cache = re-auth (fail closed)
        }
    }
}
```

注：demo 的 `GetTokensAsync` 回读用 `ExpiresIn = 3600` 近似还原（`ObtainedAt` = 过期点减 1h）；框架实现应直接持久化 `ObtainedAt` 与 `ExpiresIn` 两个原始值，避免近似。

## 3. 框架落地方案

### 3.1 配置层（`McpServerConfig`）

新增可选 `Auth` 字段，向后兼容（无字段 = `headers`，存量配置零迁移）：

```json
{
  "transport": "http",
  "endpoint": "https://mcp.datadoghq.com/v1/mcp",
  "auth": "oauth"
}
```

`auth` 取值：`headers`（默认，现状）/ `oauth`。OAuth 不需要 client secret 类配置项——DCR + PKCE 全自动；若某服务器不支持 DCR，再补 `ClientId`（静态注册）字段，当前不做（YAGNI）。

### 3.2 传输层（`SimpleMcpConnectionPool.CreateHttpTransport`）

`auth == "oauth"` 时填 `ClientOAuthOptions`：

- `RedirectUri`：`http://localhost:<port>/callback`。**端口选择**：首次授权时随机取空闲高位端口并持久化到 server 级元数据（后续授权复用同一端口，保证 DCR 的 redirect_uris 匹配；demo 用固定端口验证了可行性）。
- `TokenCache`：文件版 `ITokenCache`（见 3.3）。
- `AuthorizationRedirectDelegate`：分通道（见 3.4）。

### 3.3 Token 缓存（`FileTokenCache`）

路径：`~/.insighta/mcp/{serverName}/oauth-tokens.json`（server 级全局共享——chat / run / 子代理天然共用一份 token）。

实现要点（demo 已验证）：
- 序列化 `AccessToken` / `RefreshToken` / `ObtainedAt` / `ExpiresIn` / `TokenType`；
- 损坏/缺失回落 null（fail closed = 重新授权），复用 `ReadAllBytesSafe` 剥 BOM（#48 教训，`SessionTodoStore` 同族）；
- 原子写（临时文件 + `File.Move`），参照 `SessionToolPermissionStore`；
- **脱敏管道边界**：token 文件绕过 `ToolResultProcessor` 属预期（它不是工具结果）；但 `read_file` / `bash cat` 读到该文件时脱敏 pipeline 应覆盖（access token 是 JWT，现有 PEM/键值规则不一定命中——落地时补一条 `access_token`/`refresh_token` 键值规则验证）。

### 3.4 授权交互分通道（核心设计决策）

**默认体验（元培拍板）**：连接时若需要授权，自动打开浏览器 → 用户点一下确认 → 回来继续干活——全程无需手动跑命令。token 缓存命中（含过期前 SDK 自动 refresh）则完全无感。只有 refresh token 也失效时才重新走一次浏览器授权。`mcp login/logout` 仅作为主动管理入口，不是主路径。

授权是**一次性、交互性**动作，token 缓存是全局的——与权限持久化"会话内授权、复用继承"哲学一致：

| 通道 | 行为 |
|------|------|
| `mcp` 命令（交互） | 主授权入口：浏览器 + loopback 监听（demo 即此形态）。`insighta mcp login <server>` / `mcp logout <server>` 供主动管理（提前授权/吊销） |
| chat（交互） | 缓存命中 → 直连；未命中/过期 → 自动打开浏览器授权（LoopbackListener 复用），授权完连接继续 |
| run IPC / 非交互 | **不弹浏览器**（无终端在环，弹了也没人点）。缓存命中 → 直连；未命中 → 该 server 的工具注册失败（明确错误信息引导在 chat 或 `mcp login` 完成一次授权），不影响其他 server |
| 子代理 | 无感知（继承父的连接池与 token 缓存） |

这避免了 run 协议增加新的 `oauth.request` 事件类型（浏览器授权没法在宿主 UI 里代劳，语义也不对）。

### 3.5 命令面（`mcp` 子命令扩展）

- `mcp add <name> --transport http --endpoint <url> [--auth oauth]`
- `mcp login <server>`：主动触发授权（browser + loopback），成功后提示
- `mcp logout <server>`：删除 token 文件
- `mcp list`：增加认证列（`headers` / `oauth (token valid until ...)` / `oauth (no token, run mcp login)`）

### 3.6 错误与边界

- 401 + token 刷新失败（refresh token 过期/吊销）：清缓存 → 非交互通道报"需重新授权"；交互通道直接重新走授权。
- DCR redirect_uris 复用：Datadog 等支持 DCR 的服务器按 client 持久化 redirect_uris，端口必须稳定（3.2 已覆盖）。若 `ResponseDelegate` 拿到 client_id/secret，存 server 级元数据文件，后续跳过 DCR。
- 多 server 并发授权：loopback 监听按 server 独立端口，互不冲突。

## 4. 实施清单

1. `McpServerConfig.Auth` 字段 + CLI 配置读写（`mcp add --auth`）
2. `FileTokenCache`（`~/.insighta/mcp/{server}/oauth-tokens.json`）+ `LoopbackAuthListener`（`InsightaAI.Agent.Mcp` 或 CLI 层）
3. `SimpleMcpConnectionPool.CreateHttpTransport` OAuth 分支
4. `mcp login/logout` 子命令 + `mcp list` 认证状态列
5. 脱敏规则补 `access_token`/`refresh_token` 键值匹配 + 验证
6. 实弹验收：`mcp login datadog` → chat 里调 Datadog 工具 → run IPC 下缓存直连零授权 → delete token 后 run 报引导性错误

## 5. 不做的事

- 不做 `auth=oauth` 之外的 OAuth 变体（client credentials / JWT bearer——Datadog 支持 id-jag 但那是企业 SSO 场景，后续按需加）
- 不做 run 协议 `oauth.request` 事件（3.4 已论证）
- 不做 token 文件加密（与 config.json 明文 API key 同一信任边界；DPAPI 加密可作为后续增强项）

## 6. 落地差异记录（2026-12-08 实施）

设计 → 实施的差异以本节为准；未提到的条目按设计落地。

### 6.1 存储被推翻：文件 → SQLite（元培拍板）

§3.3 的文件方案（`~/.insighta/mcp/{serverName}/oauth-tokens.json`）实施后又被推翻：token/refresh_token/DCR client_secret 属敏感信息，**不允许明文落盘**（2026-12-08 拍板）。终态：

- 存储 = `insighta.db` 表 `mcp_oauth_credentials`（`SqliteMcpOAuthCredentialStore`，复用会话/项目同库）
- 身份键 = `endpoint_url|server_name|scope` 三元组明文主键（设计稿无 scope 维度——scope 是 provider scope 引入后的新轴；不做 hash：同三元组在 mcp.json 本就明文，hash 主键是伪安全，`server_name/endpoint_url/scope` 三列明文保留供对账）
- 统一契约 `IMcpOAuthCredentialStore`（token cache + 授权状态 + status/clear），core 连接池与 CLI 命令面共用；`McpOAuthStoreFactory` 是唯一构造点，宿主替换走自带 pool 的 `McpRegistry` 注入缝
- logout 只清 token 列，保留 DCR client/端口（§3.6 复用语义在 SQLite 里延续）
- 原文件实现（InsightaOAuthStore）已删除；两代存储间不迁移，换后端后需重新 `mcp login`

### 6.2 新增：严格校验（设计稿没有）

- `McpOAuthValidation.Validate` 纯函数（CLI 与连接池共用）：auth 只认 `oauth`；OAuth 只属 http/sse；stdio+oauth 是配置错误，一律硬失败不降级
- `mcp login/logout` 对非法组合直接报错；`mcp add/update` 在**合并后配置**上重跑矩阵校验（覆盖「保留旧 auth 但 transport 改 stdio」路径）

### 6.3 新增：授权状态与 scope 字段

- `McpServerConfig` 增加 `OauthScopes`（`--oauth-scopes`，设计稿假定单 scope 由服务器决定；实际 Datadog 等要求显式传 `mcp_all`）
- `mcp list` 认证列按身份读真实状态（`oauth (token valid until ...)` / `oauth (no token, run mcp login)`）
- `JsonMcpServerProvider` 携带 scope（global/project），身份键随之三元组化

### 6.4 连接池加固（review 产出，设计稿没有）

- loopback 监听**提前绑定**到 client 构造阶段（授权回调发生在几十秒后，晚绑定有端口被占风险）；端口被占 → 丢弃旧 DCR 状态换端口重注册（mcp-remote 同款策略）
- 监听器生命周期 lease 化：授权委托消费后自释放，缓存命中/构造失败路径由 finally 兜底——所有路径恰好释放一次
- 连接 Lazy 故障自清（一次 OAuth 失败不在进程内缓存为毒丸）
- DCR `ResponseDelegate` 回存 client_id/secret（§3.6 设计保留）

### 6.5 未落地（进 TODO.md）

- **§3.4 表格第 3 行（run IPC / 非交互通道）未实现**：当前 run 下遇到未授权 server 仍会弹浏览器并挂 3 分钟超时；设计目标是不弹浏览器、该 server 工具注册失败并给引导信息（不影响其他 server）。需要 pool 感知通道交互性，是独立后续项。**→ 2026-12-14 拍板关闭（§7.3）**："弹浏览器 + 超时失败"确认为预期行为，通道分流方案否决；本条不再是待办。
- chat 中自动授权（§3.4 第 2 行）依赖连接时序，实弹只验证了 `mcp login` 主路径；chat 场景待回归
- `mcp` 成功输出此前显示为 `?` 并非 U+2713 字形缺失，而是源码误写了 ASCII `?`（`[green]?[/]`）。2026-12-09 已纠正为 `[green]✓[/]`，覆盖 add/update/login/logout/remove/test 六条成功路径；实弹 `mcp test` 输出 `✓ MCP server ... connected (...)`

### 6.6 新增：public client 预注册（2026-12-11，Atlassian 实弹问题）

**问题**：`mcp test atlassian`（`https://mcp.atlassian.com/v2/mcp`）DCR 全挂。根因：MCP C# SDK 1.3.0 内置 DCR 硬编码 `token_endpoint_auth_method=client_secret_post`（csharp-sdk issue #1611，`ClientOAuthProvider.PerformDynamicClientRegistrationAsync`），而 Atlassian 授权服务器（auth.atlassian.com）对 MCP 客户端只接受 public client（PKCE + `none`）。实测证据：同一端点发 `none` → 注册成功（`client_profile=ai.dcr3p`）；发 `client_secret_post` → 400，响应体与用户所见错误一字不差。Atlassian 的 issuer 带混淆路径段（`auth.atlassian.com/VCeDsk8ZHncYF1g234fKtc4lNipbBhu3`），DCR/well-known URL 是元数据合法路径，不是网关异常。

**机制**：`PublicClientPreRegistrar`（`Mcp/OAuth/`）在 SDK 建连前自行完成发现与注册：

- 发现链（MCP 授权规范）：MCP endpoint 匿名 GET → 401 挑战 `WWW-Authenticate: Bearer resource_metadata="..."` → 受保护资源元数据（RFC 9728）→ 授权服务器元数据（RFC 8414；issuer 带路径时 well-known path-insert，无路径时探 host 根形态）→ `registration_endpoint`。广度刻意窄于 SDK 发现（不做 `openid-configuration` 变体等候选；带路径 issuer 不回退探 host 根，避免在 SDK 不查的位置读到不一致元数据）——发现失败一律静默回退 SDK，可接受
- **门控对齐 SDK 实际选择**（pi review M1）：SDK 跳过 DCR 后按 `TokenEndpointAuthMethodsSupported.First()` 选认证方法（缺失列表时默认 `client_secret_post`）。仅当 First() 恰为 `none` 时按 RFC 7591 注册 public client（client_name=insighta-cli，redirect=loopback 回调），client_id 回存 `McpOAuthServerState`（§3.6 复用语义不变）；`none` 排在后面的服务器必须回退——预注册会让 SDK 以空 secret 发 token 请求，把原本经 SDK DCR 可用的服务器弄坏
- **scope 镜像 SDK 优先级**（pi review m1）：challenge `scope="..."` → PRM `scopes_supported` → `--oauth-scopes` 显式配置（SDK `GetScopeParameter` 同序），避免预注册 scope 与 SDK 后续授权请求 scope 不一致
- **回退语义**：发现链任何一步失败（无 401 挑战 / 无 registration_endpoint / First() 非 none / 注册被拒 / 网络异常）→ 返回 null 静默回退 SDK 内置 DCR——Datadog 等接受 client_secret_post 的服务器不受影响；取消（OCE）原样传播不视为失败；失败原因 Debug 日志（AgentFactory / CliAgentRuntime 建连路径已接 loggerFactory）

**连接池接线**：`AcquireOAuthLease` 改异步（`AcquireOAuthLeaseAsync`）；端口绑定后 state 无 ClientId 时先预注册并落 state；`ClientOAuthOptions.ClientId` / `ClientSecret` 改取合并后的 state（原 `state?.ClientId` 在预注册后是旧值）。SDK 见到 ClientId 即跳过内置 DCR。

**已知限制**：SDK 的认证方法选择无法从 options 指定（#1611），门控靠「只在 First() = none 时预注册」规避；升级 SDK 是长期解。池级接线（预注册 → newState → SaveState → ClientOAuthOptions）无单测——5 行决策逻辑不值得抽取，靠实弹验收兜底。

**测试**：`PublicClientPreRegistrarTests`（stub handler 覆盖发现链 + 全部回退契约 + 取消传播）已过；**实弹验收待执行**：`mcp test atlassian` 弹浏览器完成授权 → token 落库 → 二次连接零授权。

## 7. OAuth 自动协商（auto auth）与配置简化（2026-12-14 立项）

> 状态：已实施（CLI 侧），待实弹验收。目标：接 OAuth 服务器不再需要任何认证配置——配置一条 endpoint 即可，连接时自动协商（`auth` 字段整体移除，§7.1 第二次拍板）；§6.5 第 1 条遗留项（run 弹浏览器挂 3 分钟）随 §7.3 拍板关闭（弹浏览器 + 超时失败确认为预期行为）。
> 核心事实（本立项的调查产出）：SDK 1.3.0 `ClientOAuthProvider` 在 `options.OAuth != null` 时内建完整的 401 协商（`HandleUnauthorizedResponseAsync`：解析 `WWW-Authenticate` → resource metadata → authorization server → DCR/授权码 → 重试）；空 `ClientId` 自动走 DCR（§2.3-4 实弹结论）。自动协商无需预探测——401 就是规范定义的协商信号，SDK 已代劳。

### 7.1 `auth` 字段移除（2026-12-14 元培第二次拍板，替代原三态方案）

> 拍板记录：设计稿原提"三态语义矩阵（auto/oauth/headers + headers 门控）"，元培否决——**行为已经是 auto，再定义一个显式 auto 值很奇怪**；不用显式区分 headers 还是 oauth。`auth` 配置字段整体移除，`oauthScopes` 保留为唯一认证配置项（可选）。

- 语义：HTTP 传输（http/sse）一律装配 OAuth provider——缓存 token 命中直连（SDK 自动附加）；401 → SDK 内建协商（发现 → DCR/预注册 → 授权码 → 重试）。stdio 与 OAuth 无关。
- `McpServerConfig.Auth` 属性删除；存量配置 JSON 中的 `auth:"oauth"` 由反序列化忽略（无对应属性），零迁移。`mcp add/update` 的 `--auth` / `--clear-auth` 参数删除。
- **已知代价**（接受）：API key 服务器 key 错误的 401 会尝试 OAuth 协商 → discovery 失败 → 错误信息为"OAuth 协商失败"而非 401 原因（错误文案补"若使用静态 API key 请检查 headers"指引）；此类服务器首连多 1-4 个探测往返（秒级）。无"永不 OAuth"退出口（原 headers 门控方案否决的连带结果）——token 过期场景用 `mcp logout` 清凭据。
- `McpOAuthValidation`：`Validate` 只校验 stdio + oauthScopes（非法组合）；`IsOAuthCapable` = HTTP 传输（连接池装配 + login/logout/remove/test 共用判据）；`IsOAuth` / `IsPureStatic` 删除。

### 7.2 装配层改动（`SimpleMcpConnectionPool`）

- `CreateClientAsync` 的 lease 判据：`IsOAuth(config)` → `IsOAuthCapable(config)`（即 HTTP 传输）。stdio 路径零改动。授权 delegate / lease 生命周期零改动（§7.3 拍板）。
- `CreateHttpTransport`：lease 非空即 `options.OAuth = lease.Options`（不变）；`Headers` 附加逻辑不变。
- **预注册门控**（`PublicClientPreRegistrar`）：现有 `state.ClientId` 存在即跳过的逻辑天然适配 auto——发现链与 DCR 成本只发生在首连（state 落库后为零）。首连多 1-4 个 HTTP 往返（匿名 GET + 元数据 + 可能的 DCR），秒级，可接受。
- 端口与 lease 策略完全不变（§6.4：提前绑定 + lease 化生命周期 + 冲突换端口重 DCR）。每 HTTP server 连接期间占用 1 个 loopback 端口的成本，v1 接受；"缓存命中时懒绑定"列为后续优化方向（涉及 SDK token 判定重写，不进本次）。

### 7.3 统一授权行为（2026-12-14 元培拍板，连接池保持宿主中立）

> 拍板记录：设计稿原提"按通道分流（chat/run 传 OAuthInteractionMode）"，元培否决——**chat/run 不是"屏幕前有没有人"的判定依据**：run 手动执行时人就在场（弹浏览器授权成立），chat 也可能无人值守；用通道猜"有没有人"是拿不准的代理指标。OAuth 授权码流程天然是用户在场的交互式流程，规范无非交互模式；无人值守的正解是 token 缓存（授权一次长期免交互），超时失败是兜底。

- 连接池**不感知宿主通道**，不加 `OAuthInteractionMode` 类参数，所有通道统一行为：授权需要人时打开浏览器（现状 `AuthorizeViaBrowserAsync` 流程），3 分钟超时 → 该 server 建连失败，错误信息含 `insighta mcp login <name>` 引导（现状文案已有），不影响其他 server。
- token 缓存命中时浏览器不被打开，所有通道无感直连（§3.4 既有语义）。
- **§6.5 第 1 条遗留项就此拍板关闭**：原设计目标"run 不弹浏览器、fail fast"作废；"弹浏览器 + 超时失败"即预期行为（现状统一化，非新增语义）。无人值守场景（desktop 定时任务 / CI）弹出无人点击的浏览器、3 分钟后失败——频率低（首连授权后 token 长期缓存），接受。
- desktop 场景零改动获益：run 子进程弹浏览器 → 用户在电脑前点确认 → 授权完成 → 任务继续。

### 7.4 管理命令面（`mcp-cli-contract.md` §9 同步增补）

- `mcp add/update`：`--auth` / `--clear-auth` 参数删除；`--oauth-scopes` 保留（可选，仅 http）。接 OAuth 服务器零认证参数。
- **update 的 transport 切换整体一致性**（2026-12-14 元培拍板）：参数族按形态整体处理——http 形态 = endpoint/headers/oauthScopes，stdio 形态 = command/args/env。切换时对方形态字段自动清空（yellow 提示）；新形态必备参数缺失报错（切 stdio 需 `--command`，切 http 需 `--url`），不允许残缺配置落盘；显式给的对方形态参数沿用 add 先例（stdio + `--header` 警告丢弃、stdio + `--oauth-scopes` 报错）。
- `mcp login` 目标判据：`IsOAuthCapable`（HTTP 即登录目标）；stdio 报"无需登录"。
- `mcp list` 认证列（遵守 2026-12-09 拍板：list 是配置视图，不打开凭据库）：`auto`（HTTP server）/ `-`（stdio）。`--json` 不再输出 auth 字段（`McpServerJsonItem` 已删，desktop 按缺字段处理）。token 运行时状态仍由 `mcp test` 承担。
- `mcp logout`：对 auto server 同样可用（清 token 列，保留 DCR client）。

### 7.5 错误面（统一行为，无通道差异）

| 场景 | 行为 |
|---|---|
| 未授权（401 可协商） | 打开浏览器，用户点确认后继续；3 分钟无人操作 → 超时失败 + `mcp login` 引导 |
| discovery 失败（非 OAuth 服务器 401，如 key 错误） | 报"OAuth 协商失败——若该服务使用静态 API key 请检查 headers" |
| refresh 失败（授权过期） | 重新走浏览器授权（同第一行） |

### 7.6 实施清单与验收

1. ✅ `McpServerConfig`：`Auth` 属性删除（存量 JSON 反序列化忽略，零迁移）
2. ✅ `McpOAuthValidation`：极简化（`Validate` = stdio+scopes 校验；`IsOAuthCapable` = HTTP；`IsOAuth`/`IsPureStatic` 删除）
3. ✅ `SimpleMcpConnectionPool`：lease 判据换轴（`IsOAuthCapable`）；授权 delegate 流程零改动（§7.3 拍板）
4. ✅ CLI：`--auth`/`--clear-auth` 参数删除；update transport 切换参数族一致性（§7.4）；login/logout/remove/test 判据换 `IsOAuthCapable`；list 认证列 `auto`/`-`；`McpServerJsonItem` 删 auth 字段；双语文案
5. 验收：① Datadog 以**零认证配置**首连（auto）→ 浏览器授权 → 工具可用 → 二连缓存直连；② Atlassian auto 模式 public client 预注册链路；③ chat / run 下 auto server 行为一致（未授权弹浏览器或超时引导失败、已授权缓存直连）；④ update 切换 transport 的清空提示与必备参数报错；⑤ desktop 侧（另库，CLI 落地后）

### 7.7 不做的事

- 不做 token 缓存命中时的 listener 懒绑定（涉及 SDK token 判定重写，每 server 1 端口成本可接受）
- 不做 desktop 侧授权 UI（§7.3 拍板下 desktop 无需任何改动即获得 auto：浏览器弹出 + 用户点确认；"在桌面端内嵌授权流程"留待后续立项）
- 不做 OAuth 探测结果与 config 的回写（`auth` 字段不自动补 `"oauth"`——展示层从凭据状态推导，配置保持用户所写）
