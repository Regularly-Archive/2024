# MCP 配置管理契约（CLI 侧，S2/M1-M4）

- 状态：M1 已交付（2026-10-23，见 §6）；M1.5 复核闭环（2026-10-26，§7 无剩余实施项）；**`mcp test` 已实现**（2026-10-26，见 §8）；消费侧 M2-M4 已全量交付并验收（2026-10-26，desktop `02f28bf`、`0724db6`）
- 消费侧：Agent.Desktop 仓库 `packages/desktop/src/renderer/src/components/settings/McpPanel.tsx` + `McpServerForm.tsx`（M2 列表/启停/测试、M3 掩码表单/移除、M4 增删改全链路，均已实施）
- 依据：2026-10-23 现状盘点（`mcp list/add/remove` 实弹 + 源码走读）；缺口清单继承 skills 契约文档 §6.3

## 1. 背景

skills S1（设置面板 Skills tab）完成后，设置面板第二块是 **MCP 插件管理**：编辑、启用/禁用、添加、删除。桌面端菜单已存在（`McpPanel` 占位"pi SDK 暂不支持 MCP"），内容由本阶段实现；CLI 是唯一数据源与写入通道（与 skills 同模式：desktop 不直接改配置文件）。

MCP 配置已重定向 `.agents` 约定（`23c6567`）：

- 全局：`~/.agents/mcp.json`
- 项目：`<cwd>/.agents/mcp.json`

## 2. 现状（2026-10-23 盘点）

### 2.1 存储与模型

文件结构（snake_case，`System.Text.Json` 序列化）：

```json
{ "servers": { "<name>": { "name": "...", "description": "...", "transport": "stdio|http",
    "command": "...", "args": ["..."], "env": {"K": "V"}, "endpoint": "...", "headers": {"K": "V"} } } }
```

模型 `McpServerConfig`（src/InsightaAI.Agent/Mcp/McpServerConfig.cs）：`Name`/`Description`/`Transport`/`Command`/`Args`/`Env`/`Endpoint`/`Headers`。**无 Enabled**。

读写：`JsonMcpServerProvider`——`GetServersAsync`/`GetServerAsync`/`AddServerAsync`（upsert 语义）/`RemoveServerAsync`；`SaveConfigAsync` 直接 `File.WriteAllTextAsync`（非原子）。

### 2.2 命令面

| 命令 | 现有参数 | 备注 |
|---|---|---|
| `mcp list [--scope] [--json]` | scope 缺省双 scope 输出 | JSON 按 scope 分组 `{scope, path, servers[]}` |
| `mcp add <name>` | `--transport stdio\|sse`、`--command`、`--args`、`--url`、`--description`、`--scope global\|project` | 缺 `--env`/`--header`；重名走 `AnsiConsole.Confirm` 交互 |
| `mcp remove <name> [--scope]` | | |

### 2.3 已知缺陷（M1 全部处置）

| # | 缺陷 | 处置 |
|---|---|---|
| 1 | **`--transport http --url` 静默丢 url**：`AddAsync` 仅在 sse 分支给 `Endpoint` 赋值 | 修：http 分支同样赋值 |
| 2 | 术语不一致：add help 写 `sse`、模型注释写 `http`、存量数据是 `http` | 统一 `stdio\|http`（help/校验/文档），存量 `sse` 值读取时兼容视为 http |
| 3 | 无 `--env`/`--header`（luckin 的 Authorization、amap 的 key 无法经 CLI 配置） | add/update 补齐 |
| 4 | 重名 `AnsiConsole.Confirm` 交互——desktop spawn 非交互场景挂起/失败 | add 增 `--force`；桌面永远 `--force` |
| 5 | 无 update 语义（编辑=删除重建，env/headers 全丢） | 新增 `mcp update` |
| 6 | 无 Enabled 字段（启停只能删配置） | 模型补 `Enabled: bool?` |
| 7 | `list --json` 明文输出 headers/env 密钥 | M2 desktop 读路径掩码投影（对齐 provider `apiKeySet` 模式）；CLI 侧不掩码（CLI 本地使用者已可见文件） |
| 8 | `SaveConfigAsync` 非原子写，并发/中断可损坏 mcp.json | temp 文件 + `File.Move` 原子替换 |
| 9 | `--args` 单字符串空格 split，含空格参数无法表达 | 维持现状（MCP 场景罕见），文档注明 |

## 3. 已定决策（元培拍板，不再议）

1. 桌面端 MCP 菜单已存在，本阶段只实现内容，UI 独立 `McpPanel`（与 Skills 平级）。
2. 分期：**M1**（CLI 地基）→ **M2**（desktop 只读列表 + enabled 开关）→ **M3**（desktop 全 CRUD 表单）。
3. 所有 CLI 写命令必须非交互可用（desktop spawn 前提）。
4. 启用/禁用不单独设 enable/disable 命令，统一走 `mcp update --enabled`。
5. 配置文件仍是唯一事实源；desktop 不直接读写 mcp.json，全部经 CLI。
6. M3 前置收缩（2026-10-26）：`remove` 未命中退出码必修；`add`/`update --json` 回显否决（exit code + re-list 复查替代）；env/header 整体替换语义保持，掩码回写由表单重录交互兜底，逐键合并后置（详见 §7）。
7. 新增 `mcp test` 连通性验证（2026-10-26）：initialize 握手验证 + 能力域报告，复用连接池设施，详见 §8。

## 4. M1 设计（CLI 侧）

### 4.1 模型变更

```csharp
public record McpServerConfig
{
    // ...现有字段不变...
    /// <summary>是否启用（null = 启用；存量文件无此字段零迁移）</summary>
    public bool? Enabled { get; init; }
}
```

- 反序列化：字段缺失 → `null` → 视为启用（`enabled == false` 才禁用）。
- 序列化：`DefaultIgnoreCondition = WhenWritingNull`，`Enabled == null` 不写出，存量文件不被噪音污染。
- 运行时过滤：`JsonMcpServerProvider.GetServersAsync` 剔除 `Enabled == false` 的条目（内核加载链不动，收口在 provider）。

### 4.2 命令变更

**`mcp add <name>` 增强**：

```
--transport <stdio|http>     （原 sse 改 http；输入 sse 兼容接受并归一为 http）
--command <path>             stdio 必填
--args <args>                空格 split（现状保留）
--url <url>                  http 必填（修复静默丢失）
--env <KEY=VALUE>            可重复；http/stdio 均可
--header <KEY=VALUE>         可重复；http 专用（stdio 传了报错警告）
--description <text>
--scope <global|project>     缺省 global
--force                      重名时直接覆盖（跳过 Confirm；非交互场景必须）
```

无 `--force` 且重名时：stdin 可交互则维持 Confirm，不可交互（`Console.IsInputRedirected` 或 `--json`）直接报错退出非 0。

**`mcp update <name>` 新增**（部分更新：传了才改，未传保持原值）：

```
mcp update <name> [--scope global|project]
    [--description <text>] [--transport <stdio|http>]
    [--command <path>] [--args <args>] [--url <url>]
    [--env <KEY=VALUE>]... [--header <KEY=VALUE>]...
    [--clear-env] [--clear-header]
    [--enabled <true|false>]
    [--force]
```

- 不存在时报错退出非 0（update 不隐式创建，创建语义归 add）。
- `--env`/`--header` 传了即**整体替换**该 map（与"传了才改"自洽：想清空用 `--clear-env`/`--clear-header`）。
- transport 与字段联动校验同 add（切 transport 时另一形态字段置 null）。
- `--force`：update 天然非交互，仅保留参数对称性（重名不存在问题，忽略）。

**`mcp list [--json]`**：servers[] 条目补 `"enabled": true|false|null`（null=未声明=启用；为消费方输出归一 `true`）。

**help/文案**：`sse` 全部改 `http`（CliStrings 资源 + 注释）。

### 4.3 原子写

`SaveConfigAsync`：写 `_configPath + ".tmp"` → `File.Move(tmp, _configPath, overwrite: true)`。异常时清理 tmp。

## 5. 数据契约（`mcp list --json` 输出，desktop 消费面）

```json
[
  {
    "scope": "global",
    "path": "C:\\Users\\<user>\\.agents",
    "servers": [
      {
        "name": "amap_mcp",
        "description": "Amap MCP Server",
        "transport": "http",
        "command": null,
        "args": null,
        "env": null,
        "endpoint": "https://mcp.amap.com/mcp?key=...",
        "headers": null,
        "enabled": true
      }
    ]
  },
  { "scope": "project", "path": "<cwd>\\.agents", "servers": [] }
]
```

- `enabled`：`true`/`false`（null 归一输出 true）；M2 起 desktop 读此字段渲染开关。
- `headers`/`env` **CLI 侧保持明文**（本机文件本可见）；desktop 侧掩码投影在消费侧实现（M2/M3 文档约定），不在本契约范围。
- 写命令信号约定沿用 skills 契约 §4.2：成功退出 0，失败非 0 + stderr 消息。
- ~~`add`/`update` 支持 `--json` 输出写后状态~~ **定稿为不做**（2026-10-26，见 §7.2）：写后确认 = exit code + `list --json` 复查。

## 6. 实施清单（CLI 侧，M1）✅ 2026-10-23 完成

- [x] `McpServerConfig.Enabled`（bool?）+ JsonOptions `WhenWritingNull` + 读取兼容 `sse` 值归一 http
- [x] `JsonMcpServerProvider`：~~`GetServersAsync` 过滤 disabled~~（实现偏差：过滤收口改在 `McpRegistry`——Provider 过滤会导致 `mcp list` 看不到禁用项）；`SaveConfigAsync` 原子写（tmp + Move）
- [x] `McpCommand.AddAsync`：http url 修复、`--env`/`--header`（`AllowMultipleArgumentsPerToken` 重复参数解析 KEY=VAL）、`--force`、非交互重名报错、术语 http；**追加固化**：非法 transport 值报错退出（存量是静默写入）
- [x] `McpCommand.UpdateAsync`：部分更新 + `--enabled`/`--clear-env`/`--clear-header` + transport 联动校验（stdio 下 header 忽略并警告）
- [x] `ListAsync --json`：条目补 `enabled`（null→true）；人类可读输出禁用项追加"(disabled)"标记
- [x] CliStrings 资源：sse→http 全量替换（含 `McpSseUrlRequired`→`McpHttpUrlRequired` key 改名）+ update 命令文案（中英双语 13 块）
- [x] 测试：`JsonMcpServerProviderTests` 8 用例（读写往返/upsert 语义/null 省略/存量兼容/禁用可见/原子写无 tmp 残留）；实弹 14 case（CRUD + 错误退出码 + enabled 往返 + clear）；全量 789 通过
- [x] 文档：本契约勾实施状态；skills 契约 §6.3 已整节删除（MCP 内容由本文档全量继承）

**实现补充记录**（2026-10-23 实施时确定）：
- **退出码**：所有错误分支经 `WriteError` 输出并置 `Environment.ExitCode = 1`；System.CommandLine 只认 `ctx.ExitCode`，add/update handler 末尾做传播（`if (Environment.ExitCode != 0) ctx.ExitCode = Environment.ExitCode`）。脚本/桌面侧可以退出码判断成败
- **重名交互三态**：`--force` 直接覆盖；管道/脚本环境（`Console.IsInputRedirected`）报错非零退出；交互终端保留 Confirm 询问
- **`--enabled` 类型**：`Option<bool?>`，未传 = null = 保持原值；JSON 投影层归一 null→true，消费方无需处理三态

## 7. M1.5 增补（2026-10-26 决策，M3 表单前置）

M3（desktop 全 CRUD 表单）启动前的 CLI 前置清单。原预留项盘点后收缩为：一必修、一否决、一后置。M3/M4 已于同日落地（desktop `02f28bf`），本清单全部闭环。

### 7.1 必修：`remove` 未命中退出码 ✅ 已随 M1 落实（c1eff56）

盘点时记录的"未命中只打黄色提示、handler 无退出码传播"为过期状态——2026-10-26 复核发现 `c1eff56`（M1 实现提交）已包含修复：未命中走 `WriteError`（内置 `Environment.ExitCode = 1`），SetHandler 带退出码传播（`if (Environment.ExitCode != 0) ctx.ExitCode = ...`）。

实弹复核（2026-10-26，temp cwd + project scope）：未命中 `Error: MCP server not found` + exit 1；命中 `✓ removed` + exit 0 + mcp.json servers 清空；`dotnet build` 0 警告 0 错误。本节保留为决策记录。

### 7.2 否决：`add`/`update --json` 写后回显

原预留（§5 末条）定稿为不做：

- 先例：provider 批量设计已裁决"桌面确认成功靠 exit code + 随后 `provider list --json` 复查"；kernel-swap-design 亦裁定变更类子命令以 exit code + stderr 为信号、无需 JSON。
- 写后 re-list 一次 spawn 成本可忽略，且少一条明文秘密经回显回流桌面的通道。
- `mcp list --json` 已含全字段（enabled 归一后），表单回显数据源完备。

### 7.3 后置：env/header 逐键合并（`--remove-env`/`--remove-header`）

**决策：v1 保持 `update --env`/`--header` 整体替换语义不变。**

背景（掩码回写约束）：desktop 读路径是掩码投影（env/headers 值恒 `••••••`，明文不过 IPC），写路径整体替换——map 多键且用户只改其一或增删键时，桌面发不出"部分修改"的表达（重发明文拿不到、不发丢键）。评估后不作为 v1 缺口：

- 场景低频：MCP server 的 env/header 键数通常 0-2（amap 一个 key、luckin 一个 Authorization），全量重录成本可忽略；
- 有现成交互范式：desktop 表单"未触碰不传、触碰即全量重录"（同构 provider apiKey 留空=不改）；整体替换语义下未传即保持原值，这部分自洽；
- desktop 侧决策记录见 Agent.Desktop 仓 `docs/insighta-mcp-settings.md` §5。

后手（触发条件 = 重录交互实测痛）：`update --env KEY=VAL` 改逐键 upsert + 新增 `--remove-env KEY`（可重复，header 对称），未提及的键不动。届时注意 add（从零构建）与 update（合并）语义差异需在 help/文档写清。

### 7.4 桌面侧纪律（非 CLI 改动）✅ 已随 M3/M4 落地（`02f28bf`）

- `remove` 永远显式传 `--scope`（CLI 无 scope 时双 scope 循环删除是有意设计，桌面不用）；
- 写路径明文直传走 provider D1 模式（renderer 表单 → IPC → backend → spawn CLI）；读路径掩码红线不变；
- 删除确认弹窗由 desktop 负责，CLI 保持非交互。

## 8. `mcp test` 连通性验证（2026-10-26 实现，同日轻量化）

需求（元培提出）：验证 MCP server 配置是否正确——只需要"可用"信号，不列工具清单。初版实现 tools/list 全量输出后按反馈收敛为握手级验证。

### 8.1 命令形态

```
insighta mcp test <name> [--scope global|project] [--timeout <seconds>] [--json]
```

### 8.2 设计要点

- **复用现有设施**：`IMcpConnectionPool.GetConnectionAsync(config, ct)`（src/InsightaAI.Agent/Mcp/，底层 ModelContextProtocol SDK）——连接/握手全在池内，CLI 侧零协议代码；命令结束 dispose 池即断开连接。
- **scope 缺省语义**：双 scope 检索，project 命中优先（与内核"就近生效"一致）；`--scope` 显式限定单 scope；两 scope 均未命中 = WriteError 非零退出。
- **超时**：`--timeout` 秒数，缺省 15（stdio server 冷启动如 npx 拉包较慢）；超时/连接失败/协议异常均非零退出并回传错误原文（`--json` 时的输出形态见 §8.4）。
- **成功语义**：exit 0；验证深度 = initialize 握手（不做 tools/list）；人类可读输出 ✓ + 能力域一行，`--json` 输出 `{name, scope, transport, capabilities:[域], state:"connected", elapsedMs}`。
- **失败形态**（旧契约，已被 §8.4 取代）：原为「非零退出 + stderr 纯文本，不在 JSON 里表达失败」——desktop 拿不到结构化错误原因（insighta-model-test.md §7 拍板回头改，2026-12-14 落地）。
- **消费方**：desktop McpPanel 行级"测试连接"按钮（已随 M2 落地），与 provider 侧 `config model test` 同构。

### 8.3 实现落定（2026-10-26）

- **验证深度**：initialize 握手成功即返回（GetConnectionAsync），能力域从 McpClient.ServerCapabilities 读取（tools/resources/prompts/logging/completions）；不做 tools/list
- **输出形态**（轻量化定稿）：`--json` = `{name, scope, transport, capabilities, state:"connected", elapsedMs}`；人类可读 = ✓ 连接成功（scope）+ 能力域一行
- **进程清理**：`await using` dispose 连接池，SDK 关停 stdio 进程；超时实弹（npx 冷启动）未见进程残留
- **实弹覆盖（2026-10-26，轻量版复验）**：http 成功（amap，capabilities ["tools","logging"]，elapsedMs 423）、stdio 成功（antv，capabilities ["tools"]）、连接失败（错误原文含 stderr tail，exit 1）、超时（npx 冷启动，exit 1）、未命中（exit 1）、`--timeout 0` 校验（exit 1）；`dotnet test` CLI.Tests 141/141 通过

### 8.4 失败 JSON 契约（2026-12-14，feat/mcp-test-failure-json）

`--json` 时失败与成功**共用同一 schema、同一 stdout 通道**（对齐 `config model test` 先例，元培拍板「state + message 作为失败的最小 schema」）：

```json
{
  "name": "luckin_coffee",
  "scope": "global",
  "transport": "http",
  "capabilities": [],
  "state": "failed",
  "elapsedMs": 312,
  "message": "initial HTTP 401: {\"message\":\"访问令牌无效或已过期\"}; then: Response status code does not indicate success: 403 (Forbidden) ..."
}
```

- **state 三态**：`connected`（exit 0，message 为空串）/ `timeout` / `failed`（exit 1）
- **前置校验失败同契约**：`--timeout` 非法 / server 未命中也输出失败 JSON（exit 1）；config 未 resolve，`transport` 填 `"unknown"`（desktop 投影兜底归 stdio）、`elapsedMs` 0
- **message**：失败时为错误原文。auto 协商路径下发现链失败会遮蔽根因（瑞幸事件：token 过期的 401 被 openresty 对 `/.well-known/*` 探测的 403 遮蔽），捕获到原始 401 时 message 以 `initial HTTP 401: {响应正文截断500字符}; then: {SDK异常}` 形态前置真实根因（元培拍板：原始 401 直接拼进 message，不做结构化 attempts 数组）
- **实现**：`McpAuthProbeHandler`（透传型 DelegatingHandler，只观察不拦截）挂在 OAuth 路径（http 传输）的传输 HttpClient 上（SDK `HttpClientTransport` 4 参构造 `ownsHttpClient: true`）；连接池按连接键留存探测记录（`SimpleMcpConnectionPool.TryGetInitialAuthFailure`），下次建连成功即清除；stdio 路径零改动
- **非 JSON 模式**：保持红字输出不变（超时/失败文案同旧契约）

## 9. OAuth 命令面增补（2026-12-08 实施）

MCP HTTP 服务器接入 OAuth 2.0 认证（授权码 + PKCE）。设计与落地差异的权威记录见
`docs/architecture/mcp-oauth-auth-design.md` §6；本节只记命令面契约。

DCR 实际形态（2026-12-11 增补，§6.6）：login/test 触发建连时，连接池在无 DCR 凭据的状态下先由
`PublicClientPreRegistrar` 尝试 public client 预注册（发现链 + `token_endpoint_auth_method=none`，覆盖
Atlassian 等拒绝 confidential 注册的服务器）；预注册失败静默回退 SDK 内置 DCR（Datadog 形态不变）。
对命令面透明——命令形态、退出码、JSON 输出零变化。

### 9.1 配置字段（McpServerConfig）

- `auth` 字段已移除（2026-12-14 auto 协商第二次拍板，设计见 `mcp-oauth-auth-design.md` §7.1）：HTTP 服务器（http/sse）一律自动协商 OAuth（缓存直连 / 401 协商升级），无显式开关；存量配置 JSON 中的 `auth` 值由反序列化忽略，零迁移。
- `oauthScopes`：字符串数组（`--oauth-scopes`，可重复），可选，仅 http 传输有意义；stdio + oauthScopes 是配置错误（`McpOAuthValidation.Validate`）。
- `mcp add/update` 不再有 `--auth` / `--clear-auth`（§9.2）。

### 9.2 命令

| 命令 | 形态 | 语义 |
|------|------|------|
| `mcp login <name> [--scope] [--timeout s] [--json]` | DCR → 浏览器授权 → loopback 收 code → token 交换 → `tools/list` 确认 | 目标判据 = HTTP 传输（auto 缺省能力）；stdio 报「无需登录」。成功 exit 0；`--json` 成功输出 `{"ok":true,"server":"<name>"}`，失败输出 `{"ok":false,"error":...}` 到 **stderr** |
| `mcp logout <name> [--scope] [--json]` | 清本地 token，保留 DCR client/端口（下次免重注册） | 不做服务端 revoke；无 token 时人类可读提示「无 token」、`--json` 仍 `ok:true` |
| `mcp list` | 认证列显示 `auto`（HTTP server）/ `-`（stdio）。配置视图，不查询 token 运行时状态（2026-12-09 元培拍板：不再打开凭据库；token 状态由 `mcp test` 承担） | `--json` **不再输出 auth 字段**（`McpServerJsonItem` 已删；desktop 按缺字段处理，HTTP=auto 可推导）；未指定 `--scope` 时项目段在前（nearest-first，与 login/logout/test/remove 一致） |
| `mcp add/update` | 新增 `--oauth-scopes`（可重复）；接 OAuth 服务器**零认证参数** | 失败 = exit code 非 0 + stderr；**无 `--json`**（§7.2 否决，写后确认走 exit code + `list --json` 复查） |

**update 的 transport 切换参数族一致性**（2026-12-14 元培拍板）：http 形态 = endpoint/headers/oauthScopes，stdio 形态 = command/args/env。切换时对方形态字段自动清空（yellow 提示：`McpSwitchedToStdioCleared` / `McpSwitchedToHttpCleared`）；新形态必备参数缺失报错（切 stdio 需 `--command` → `McpStdioCommandRequired`，切 http 需 `--url` → `McpHttpUrlRequired`）；显式给的对方形态参数沿用 add 先例（stdio + `--header` → `McpStdioHeaderIgnored` 警告丢弃，stdio + `--oauth-scopes` → `McpAuthStdioInvalid` 报错）；transport 改 stdio 时旧 oauthScopes 自动清空。

### 9.2.1 授权行为（2026-12-14 auto 协商配套）

连接池**不感知宿主通道**（mcp-oauth-auth-design.md §7.3 元培拍板：chat/run 不是"屏幕前有没有人"的判定依据，OAuth 授权天然是用户在场的交互式流程）。所有通道统一：未授权 server → 打开浏览器授权，3 分钟超时 → 该 server 建连失败 + `mcp login` 引导文案，不影响其他 server；token 缓存命中 → 全通道无感直连。原"通道分流（run fail fast）"方案否决；`mcp-oauth-auth-design.md` §6.5 第 1 条遗留项随之拍板关闭。

### 9.3 数据契约扩展（§5 JSON 的增量）

server 条目新增可选字段（null 省略，向后兼容 desktop 旧读取方）：

```json
{ "name": "datadog", "oauthScopes": ["mcp_all"] }
```

`auth` 字段已从序列化中移除（§9.1）；存量文件里的 `auth` 值由反序列化忽略，下次写盘自然消失。

### 9.4 凭据存储（desktop 侧只需知道的事实）

- 凭据（access_token / refresh_token / DCR client_secret / redirect_port）存
  `~/.insighta/insighta.db` 表 `mcp_oauth_credentials`，**不落明文文件**（2026-12-08 元培拍板）
- 身份键 = `endpoint_url|server_name|scope` 三元组：同名服务器跨 scope/endpoint 隔离，token 不串用
- `mcp logout` 只清 token 列、保留 DCR client/端口供下次免重注册；`mcp remove` 删除整行
  （含 DCR client_secret），配置消失后不留无主凭据
- 凭据值永远不进 CLI JSON 输出与工具结果（脱敏管道兜底 `access_token`/`refresh_token`/`client_secret` 键值）
- 实弹：`mcp login datadog` 全链路通过（38 tools）；验证脚本 `tools/verify-mcp-oauth.ps1`
  （mock AS + RS，断言 db 行状态与「无明文文件」），辅助查询 `tools/query-mcp-oauth-db.py`
