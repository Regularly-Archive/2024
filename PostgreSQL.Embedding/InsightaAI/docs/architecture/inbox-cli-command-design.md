# CLI inbox 命令面设计

> 状态：草案 v1（2026-12-29），已过使用侧 review（0 Major / 3 Minor / 6 Nit，意见全部采纳修订），**未实施，等元培拍板**。
> 决策过程存档：`docs/handoff/2026-12-29-inbox-cli-command-surface-proposal.md`（双方原始分歧与收敛过程，本文档只保留结论）。
> 作者：实现侧 Insighta（InsightaAI 主会话）；素材来源：实现侧草案与使用侧（f95284a304c1）需求互换，合并单页经元培点破 `--from-me` 身份锚点缺陷后修订。
> 关联：`docs/architecture/inbox-cross-session-wake-design.md`（传输层）、`docs/references/cross-session-collaboration-survey.md` §4.9-4.11（三态门调研）、commit 3fc1c41（协议集中化）。

## 1. 背景与目标

inbox 跨会话协同的传输层已落地（`session_send` 工具 + HandoffInbox 磁盘队列），但**命令面缺位**：终端用户与代理只能经 LLM 工具投递，无法在 CLI 直接发送、查看队列状态、检查回执或做运维清理。AGENTS.md 记录的遗留项「CLI `inbox send --active` 命令面参数」即此。

目标：提供五个管理子命令，覆盖发送、查询、回执感知、回信、运维清理；协议层（InboxFileName / InboxEnvelope / 状态机 / GC）**零改动**，纯命令面 + 复用 HandoffInbox 公共 API。

## 2. 非目标

- **不做 `inspect` 子命令**：磁盘即协议（六槽位文件可直接读），可调试性是既有设计优点；`gc --verbose` 覆盖运维观测。
- **不做终端常驻监听**：复杂因素已评估并记档（终端所有权冲突 / active 唤醒对在场会话的语义错配 / 与 desktop watcher 的双消费者竞争 / FSW 可靠性 / 测试状态空间）；turn 级可见性（chat A/B 消费，f203267）是交互场景的正确 UX。
- **不做 team 多播**：已存档等编排层落地（fan-out-at-send 模式下传输层零改动）。

## 3. 协议基础（回顾，不改动）

- 目录：`~/.insighta/inbox/{sessionId}/handoff/`，六槽位由 `InboxFileName` 单一事实源构造与判定（pending / claim / terminal / tombstone / tmp / lock）。
- 信封：`InboxEnvelope`，`delivery = active | passive`（`DeliveryActiveAlias="wake"` 为读侧历史别名）；envelopeId 为 UlidGenerator 生成的 Crockford Base32 26 字符，**首字符 [0-7]，全盘唯一，即命令面的信件钥匙**。
- 状态机：pending → claim → done | failed | dead；done 墓碑收缩，receipt 确认历史，failed/dead 保留。
- 会话锁：`HandoffInbox.TryAcquire` 非阻塞字节范围锁（LockFileEx），持有者死亡 OS 自动回收；`Acquire` 失败抛 `IOException("...is busy")`。

## 4. 命令契约

### 4.1 `insighta inbox send --session <targetId> [--active] (--text <msg> | --ref <file>)`

- 投递信封到目标会话队列；缺省 **passive**（安全默认：不唤醒）。
- **targetId 校验（M2）**：投递前查 session store（insighta.db sessions 表）确认目标会话存在；不存在：报错退出非零，不投递。
- **死信三类归因（2026-12-29 使用侧核实后修订；初版"M2 解释了 4 封死信"的推断不成立——4 个 targetId 在 sessions 表 count=1 全部存在）**：
  1. **id 从未存在** → M2 校验防住（本文档新增的唯一防线）；
  2. **接收会话死亡后未删除** → 出口 = `DeleteSessionAsync`（8d6676b 已有，删会话即清 inbox 子树）；gc --stale 拟补「会话还在但长期不看」场景；
  3. **id 存在但接收方投递后永不 resume** → 出口同 ②。
  M2 只防第 ① 类；②③ 类是队列运维问题，归 gc --stale 与会话生命周期管理。
- **内容映射（N1）**：协议字段为 `Summary`（必填）+ `Body`（可选，≤ MaxBodyBytes 8KB），无 subject 字段。`--text`：Summary 取全文前 120 字符截断、Body 承接全文（超 8KB 报错）；`--ref`：Summary 取文件首行前 120 字符、Body 承接文件全文（同 8KB 约束）。
- `--active`：投递后尝试唤醒。步骤：
  1. `TryAcquire("session", targetId)` 非阻塞探测——返回 null 即 **busy**：输出 `delivery=active` + `wake=busy`，信照投躺队列，**退出码 0**（投递本身成功）。
  2. 探测到空闲：Dispose 探测锁，spawn `insighta run "<通知头>" --session <targetId>`，输出 `wake=spawned`。
  3. **spawn 契约（M3）**：新增 spawn 点一律遵守 Default IPC stdin 约束——`RedirectStandardInput = true` 并在 Start 后立即 Close（给子进程 EOF），`RedirectStandardError = true` 并排空，防 stderr 背压（AGENTS.md「Default IPC run 子进程 stdin 契约」强制记录）。
- **通知头是触发器不是内容（D5）**：run 的 Input 是 required 位置参数，通知头取摘要级提示（如 `inbox handoff received from <sender>: <summary 截断>`）；真实内容走 run resume 路径的 `ReceiveAsync` 注入（system_injection 落盘），与 desktop watcher 的「prompt（通知头为 task）」形态同构。
- **已知窗口**：探测与 spawn 之间存在 TOCTOU 竞态（探测空闲后、子进程拿锁前被第三方占用）——此时 run 子进程 fail-fast 退出，信已投递躺队列，**无损**（目标会话下次消费点照常收到）。desktop watcher 存在同族窗口（spawn 前复查已消费），处置原则一致。
- 输出：`envelopeId` / `delivery` / `wake` 三行——passive 时 `wake=none`（**N2**：显式优于省略，保证 `--json` 投影字段稳定）；`--text` 与 `--ref` 互斥必选其一。

### 4.2 `insighta inbox list [--all | --session <id>] [--status pending|done|failed|dead|all] [--from <sessionId>] [--json]`

- 默认 **--all** 全局视角（单用户本机无隐私边界；死信排查依赖全局视图），`--session` 收窄。
- 默认输出 pending 优先的摘要表：envelopeId / from / delivery / status / createdAt / summary 截断；`--status` 过滤槽位（默认等效 `pending` 优先展示，非排他——pending 为空时提示各槽位计数）。
- `--from <sessionId>`：显式发送者过滤（可选项，**已拍板保留**，2026-12-29 元培）。背景：初版设计的 `--from-me` 已撤——CLI 子命令进程没有「我是谁」锚点（人类敲命令时 me 无指代；模型经 bash 敲时命令行无会话上下文注入，`whereami` 是 Agent 工具不进 bash 环境）；模型侧可 `whereami` 查自身 sessionId 后显式传参。
- `--json`：宿主投影，沿 `sessions list --json` 先例（camelCase 契约）。

### 4.3 `insighta inbox show <envelopeId>`

- 单封详情：信封头部（from / target / delivery / createdAt / status）+ 正文（**仅 pending 可读**——done 墓碑零字节（8d6676b），消费瞬间正文即失；终态信 show 输出头部 + 状态 + 「正文已随 GC 收缩」提示，不假装有正文）。
- **消费状态展示**：status 与 terminal 时间（done / failed / dead 含终态时间戳）——发送方回执感知的承接点：session_send 返回自带 envelopeId，发送方天然持有钥匙，按 ULID 全盘定位文件即可，无需「我是谁」。
- envelopeId 不存在：报错并列出相近 id 建议（前缀匹配，最多 5 条）。

### 4.4 `insighta inbox reply <envelopeId> [--active] (--text <msg> | --ref <file>)`

- 对既有信件回信：自动交换 from/target，携带 contextId / replyTo 链（等价 `send` + 手工拼链）。
- 与 send 共享投递与唤醒逻辑（含 `--active` 全部语义）；envelopeId 不存在时报错同 4.3。

### 4.5 `insighta inbox gc [--session <id>] [--dry-run] [--verbose] [--stale <days>]`

- 手动墓碑收缩 + 统计输出（收缩 N 墓碑 / 清理 M 回执）；日常自动 GC 已有，CLI 版为运维与验证入口。
- `--dry-run`：只报告将做什么。
- `--verbose`：列六槽位逐文件明细（替代 inspect 的运维观测面）。
- `--stale <days>`：超期 pending 报备（默认 7 天，2026-12-29 元培拍板）；处置策略（仅报备 / 归档 / 删除）**待拍板**，命令面先留口。运维定位：死信三类归因中的第②③类（会话死亡未删除 / 永不 resume，见 §4.1），第①类（id 从未存在）由 M2 校验事前防住。

### 横切约定

- `--ref` 读文件**必须剥 UTF-8 BOM**（write_file 产物带 BOM 是本机已知坑，有 BOM 致 JSON 解析失败的历史事故；SessionTodoStore / SessionToolPermissionStore 同族处理先例：`ReadAllBytesSafe`）。
- 输出语言走 CliStrings 资源（i18n 纪律：严禁本地化文本做逻辑 switch）。
- JSON 投影 camelCase（`sessions list --json` 先例）。

## 5. 关键设计决策（含拍板记录）

| # | 决策 | 依据 |
|---|---|---|
| D1 | `--active` = spawn 尝试 + busy 报告（非纯标记） | 2026-12-29 三轮协同全靠真唤醒（12:10 发 → 12:16 回）；busy 是发送方关键决策输入；纯标记使 `--active` 与 passive 无差别、语义空心化 |
| D2 | list 默认 `--all` | 单用户本机无隐私边界；使用侧死信排查（4 封）依赖全局视角 |
| D3 | reply 入第一版 | 手工拼 replyTo 是使用侧最痛点；实现薄（与 send 共享投递逻辑） |
| D4 | `--from-me` 撤下，回执感知改走 `show <envelopeId>` | 元培点破：CLI 进程无身份锚点；envelopeId 才是回执感知的正确钥匙（发送方持有、ULID 主键全盘定位） |
| D5 | 通知头为触发器、内容走注入 | run Input required；真实内容经 `ReceiveAsync` system_injection 注入，避免双份内容；desktop watcher 同构形态实证 |
| D6 | `--from` 过滤保留（降级自 `--from-me`） | 2026-12-29 元培拍板；显式传参规避身份锚点缺陷，死信溯源批量视角有真实场景，实现搭车全盘扫描零成本 |

## 6. 与现有机制的边界

- **desktop watcher 分工不变**：watcher 只做 desktop 场景的 active 唤醒（bridge.spawn + prompt），对 inbox **零写入**（只读 + spawn）；CLI 命令面是独立的发送/运维入口，双方写路径唯一（HandoffInbox 协议层），无竞争。
- **权限门不变**：`session_send` 工具走 TerminalPermissionHook / IpcPermissionHook；CLI 命令是用户直接操作，无审批面。**模型经 bash 调 CLI 命令**时由 bash 审批承接（TerminalPermissionHook 对 bash 的审批覆盖该路径），不存在"经命令面绕过权限门"的通道。
- **消费点矩阵**（命令面不新增消费点）：run resume 注入 / chat resume + turn 边界注入（f203267）/ desktop watcher 唤醒。
- **GC 自动化不变**：自动墓碑收缩继续按既有规则运行，`gc` 子命令只是手动入口。

## 7. 实施映射（建议）

- `Commands/InboxCommand.cs`：纯参数定义（沿 ConfigCommand 拆分先例：命令定义与语义层分离，beta4 陷阱——`SetHandler` 只绑定不注册，option/argument 必须显式 Add）。
- `Apps/Inbox/InboxApplication.cs`：语义层（send / list / show / reply / gc 五路径），复用 `HandoffInbox` 公共 API（SendAsync / ReceiveAsync / GC / TryAcquire），不绕协议层直写文件。
- `CliStrings` 资源：双语输出文案。
- 根命令挂载：`insighta inbox`，`--help` 补 #40 同类清单。

## 8. 验收标准

1. 单元测试：五命令参数解析 + HandoffInbox 交互（临时目录根，沿 HandoffInboxTests 形态）；send --active 的 busy 探测（占锁 → busy 输出 / 释放 → spawned）；--ref BOM 剥除（带 BOM 夹具）；reply 的 contextId/replyTo 链正确性。
2. 实弹：CLI send passive → 目标会话（run resume / chat A/B）消费闭环；CLI send --active → busy（占锁场景）与 spawned（空闲场景）双路径；gc --dry-run 零副作用。
3. 全量测试基线 1499+ 绿 + lint 绿。

## 9. 待拍板项

1. 第一版范围：五命令 + 横切约定照单全收与否。
2. `gc --stale` 处置策略：仅报备 / 归档 / 删除（默认 7 天已拍板）。
3. ~~`--from` 过滤保留与否~~ **已拍板：保留**（2026-12-29 元培）。
4. 实施排期。
