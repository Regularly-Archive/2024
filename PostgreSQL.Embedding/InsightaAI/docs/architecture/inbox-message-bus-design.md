# Insighta Inbox 消息总线设计

> 状态：**v1.2（2026-12-15 R4 交叉评审修订 16 项全落盘，处置记录见 §12；v1.1 = 2026-12-14/15 R3 交叉评审修订 + 方案 A 装配判据定稿 #14；v1 于 2026-12-11 元培拍板全部决策项）**——评审前史：pi 两轮（R1/R2，编号见正文）+ ChatGPT/Astra 一轮（R3，26 项：12 Major / 9 Minor / 5 Nit，全文见 [inbox-message-bus-review-r3.md](inbox-message-bus-review-r3.md)，抽查 4/4 引用核实准确）+ ChatGPT/Astra 二轮（R4，16 项：10 Major / 4 Minor / 2 Nit，全文见 [inbox-message-bus-review-r4.md](inbox-message-bus-review-r4.md)，**含 Windows NTFS + Node 22.19 文件锁实测，锁文件族选型被实验否决**）；**R3+R4 发现已全部落盘，伪代码推演姊妹篇同步修复（v1.2）；施工前置 = P0 拍板项（W2 系统锁跨运行时崩溃恢复实验）+ 三份规范性产物（完整状态迁移表 / 统一准入裁决表 / 投递确认契约）独立成节**。核心输入：[cross-session-collaboration-survey.md](../references/cross-session-collaboration-survey.md)（下称 survey，引用记 §x.x）与 [agent-invocation-design.md](agent-invocation-design.md)。desktop 证据行号于 2026-12-10 重新核实（desktop 仓 `packages/backend/src`）。
> 标记约定：已定决策直接陈述；正文中保留的 **【建议，待拍板】** 标记为草稿期历史——全部结构决策已于 2026-12-11 经元培拍板（见 §11 拍板状态表）；**参数类标记 = 已采纳建议默认值，实施可调**（租期 10 分钟、积压上限 32、done 保留 7 天、归档 30 天、tmp 清扫 1 天、GC 每小时、乒乓/速率上限 10 分钟 6 次）。

## 1. 背景与目标

### 1.1 背景

会话本体是磁盘记录 + 按需 spawn 进程，无常驻 agent 循环可供「注入」（survey §1.1）。跨会话移交工作目前纯手动：人切换会话、敲一句「读这个文档，照着做」。调研（survey §2/§3）收敛出方向：**inbox 收敛为内核底座的统一消息总线**——session 是第一个 endpoint，首发场景 session-to-session handoff；subagent 完成通知、im、定时任务、agent teams 后续都长在同一总线上（survey §4.10）。

### 1.2 目标

- 一条全局文件总线 `~/.insighta/inbox/`，CLI 内核与 desktop 共用，协议两边中立（survey §4.9 已定）。
- Endpoint 抽象：v1 仅 session endpoint（id = kernelId）；role/binding endpoint 预留扩展点（survey §4.10.1）。
- 信封协议 v1：完整 schema + 逐字段定义 + 写方原子性纪律，可直接指导实现。
- 消费状态机：pending/claim/done/failed/dead，claim 租期与崩溃回收（survey §4.10.2）。
- session endpoint 投递流水线：三态门 + 双消费者排空 + desktop 传话员（survey §4.11）。
- 权限模型：触发源 × 目标策略取交集，payload 权限字段只收紧不扩大（survey §4.10.3）。

### 1.3 非目标（不做清单）

- **Execution 落盘**：running/idle 运行态是观测不是记录，bridge 内存 map 是唯一判据（survey §4.2/§4.10.1）。
- **按信封投递**：目录结构是唯一路由事实源；信封 `to` 只做校验与审计自包含（survey §4.10.1）。
- **死信自动重放**：双执行风险 > 重投收益（survey §4.10.2）。
- **冷会话自动唤醒**：cold 只被动可见（survey §4.11.1）。
- **上下文搬运**：消息 = 文本 + 指针，绝不搬发送方历史（不变量 1，survey §3）。
- **agent 间加密**：明文落盘可审计（不变量 6；Codex 加密是反面教材，survey §2.2）。
- 跨机器协作、嵌套 spawn、共享任务列表 / teams 编排（本期，survey §6）。
- **interactive chat 通道排空**（评审 B-M9；**2026-12-14 方案 A 拍板修订边界，决策 #14；R4-m01/M01 边界补强**）：**turn 边界排空维持不做**——chat 是 Agent 直连、无 run 子进程 turn 边界可供挂排空钩子（B-M9 技术理由不变），pending 信封依赖 desktop 传话员或未来 CLI 命令处置（§7.1）。**stop 边界排空从「明确不做」调整为 per-session 可选（默认关）**：常驻 chat 等待外部事件（pi 完成通知、handoff）的场景下，人在场恰是最佳消费条件；`StopDecisionPipeline` 在 chat 已装配（TodoStopPolicy 先例），机制零新增。默认关的理由：普通对话中自动注入未读摘要是注意力污染 + 外部内容未经确认进入人在环会话；常驻等事件的会话显式开启。**开关与身份判定边界（R4-m01/R4-M01）**：① **#8 与 #14 是两把独立开关**——#8 控制 desktop 自动开轮（spawn 门），#14 控制 chat 活跃回合的 stop 消费，**按 kernelId 分开保存**（存 ui-prefs 的只是 #8 的编辑端视图；独立 chat 无 desktop 在场时须能从中立策略源读取自己的开关与有效准入，缺失/损坏/无法确认时不开启）；开关变更的生效边界必须明确——初建与 `/model` 重建均重新读取；② **装配判据按本次调用的宿主身份与执行角色判定，不按宿主类推断**——普通主 run（desktop IPC 与直接 CLI）默认允许 stop 消费、其 resume 才执行 turn-start 读取；`run --profile` 虽走 RunApplication 但具备静态预授权，**默认不参与两个消费点**（profile 是受限调用，不得把目标会话的其他未读任务带入本次执行）；内部委派从父模板构造时**显式清除** Inbox 策略、开关与已绑定收件地址（不得继承父会话的任何 Inbox 能力，防止 `with` 复制把父策略带给子代理）；外部 pi 与未声明身份默认无消费能力（#12 不变）。**可见性承诺降级（R4-m02）**：原「注入全程可见、透明度高于无人值守」**降级为条件承诺**——`AgentLoop` 当前只追加历史并继续（`AgentLoop.cs:310-315`），现有渲染面只有回放灰条（`ChatRenderer`），无实时注入通知；v1 若不新增「注入后、下一轮模型调用前」的实时显示（来源 + 条数 + 受控摘要，未准入内容只显示占位），则如实承诺「回放可见、实时静默」，不得宣称全程可见。长期不在 desktop 场景的 chat 会话靠积压上限兜底（§3.4）。
- **父→子信箱投递**（评审 R2-F4；#12 拍板后分层收口）：「一切皆 session-to-session」只对**子→父**方向成立（子会话有 kernelId，完成通知回父信箱）。**外部子代理：模型上不存在**（决策 #12）——一次性会话无持续收件身份，追加指令 = 新 delegate = 新 pi 会话，此条不设 P3 备忘。**内部子代理：v1 不做**——子会话无排空点（两个内核挂载点都不覆盖子会话执行路径）、`run --session <childKernelId>` 被既有 `GetMainSessionAsync` 过滤拒绝（`SqliteSessionStore.cs:109`，同时天然封死「把子会话当主代理拉起」的提权面）、子会话不出现在 desktop 列表（三态门恒 cold）；P3 备忘：若未来需要，路径是激活子会话复用分支（`GetOrCreateSessionAsync` 现为死代码）+ 子代理调用前信箱扫描，而非新建 endpoint 类型。

## 2. Endpoint 抽象

### 2.1 定义

**Endpoint** = 可收消息的实体，由三元组 `(kind, endpointId, role?)` 寻址：

| kind | endpointId 语义 | 状态 | 目录形态 |
|---|---|---|---|
| `session` | kernelId（12 位十六进制会话 ID，如 `3f9c2a1b8d4e`） | **v1 唯一实现** | `{endpoint}/{type}/` |
| `role` | agent teams 的角色/标签路由 | 预留 | `{endpoint}/{role}/{type}/` |
| `binding` | im 渠道绑定 | 预留 | `{endpoint}/{role?}/{type}/` |

### 2.2 寻址两层分离（已定）

- **逻辑寻址层**：发送方只声明 `{ endpoint, role? }`，不知道物理目录。
- **物理目录层**：解析钩子把逻辑地址折算成目录段——目录结构不因新 endpoint 类型而改（survey §4.10.1）。
- **desktop 句柄不可作地址**（已定）：desktop 本地 uuid（bridge runs map 键，`bridge.ts:78`）是进程内存态；发送方（会话 agent / im 网关 / scheduler）只知道 kernelId。

### 2.3 身份生命周期（session）

- **出生**：首轮 run 的 `run.started` 观测到 kernelId 时，投递管线 lazy 建目录（survey §4.11.1）。目标无会话记录（`~/.insighta/sessions/` 下无该 id）→ 投递裁决直接 `failed(target_absent)`，不建目录。**发送前裁决区分两类失败（评审 R3-m01，修复与 §4.4 的内部矛盾——目标不存在时没有任何 pending 可 rename 为 failed）**：① **发送准备失败**（接收方预检发现 target_absent 等）直接向发送方返回事实，不落任何总线文件（维持本条「不建目录」）；② **投递失败**（信封已构造落盘后裁决变化，如投递途中会话被删）信封已存在，按裁决结果迁移至 `failed(target_absent)`。裁决依据 = 发送方声明的投递确认语义。
- **死亡**：会话删除（desktop session-ops deleteInsightaSession / CLI `insighta sessions delete`）→ 存量信封转 `failed(target_deleted)`，不静默消失（survey §4.11.1）。
- role/binding endpoint 的出生与死亡规则在 P0 只定义占位语义（各自 endpoint 类型立项时细化），但**目录协议与消费状态机与本节共用**。**倾向性判据**（评审 R2-F6，防 P2-⑤ 立项时从 §2.1 字面目录形态反推错方向）：agent teams 的 teammate = **session endpoint + role 标签**（发送时把 role 解析折算成目标会话 kernelId，Claude Code teams 同构，survey §2.1），完全复用本文档全部 session 机制；role 物理目录段（`{endpoint}/{role}/{type}/`）是否需要，取决于是否存在「无会话属主的纯角色信箱」场景——若不需要，§2.1 的 role 行目录形态应理解为逻辑层的折算说明而非物理布局。
- **binding 是网关的折算表，不是总线地址**（2026-12-11 与元培讨论飞书场景澄清）：im 消息的收件 endpoint 恒为目标会话 kernelId，渠道身份（飞书/群/人）住信封 `from` + `payload`（`channel:identifier` 约定形，如 `feishou:ou_abc123`）；「渠道 ↔ 会话」映射是 im 网关的配置状态，网关查表后把 kernelId 填进 `to` 再落盘。**目标未绑定时 v1 网关直接拒收**（提示先绑定），不投「渠道信箱等人认领」——无属主信箱没有 drain 者（同 F6 的属主问题），绑定流程若要落地（消息落 binding 信箱 → desktop Held → 人指定目标会话 → 网关重投）属 P2-③ im gateway 立项细节，v1 不做。
- **role 的三种给法与目录不变性**（2026-12-11 与元培讨论 role 澄清，接 F6 判据展开）：核心纪律——**总线永远只见已解析地址**：role 解析发生在发送侧，落盘信封 `to.endpoint` 恒为 kernelId，`to.role` 只留审计附注（记录「这条消息当时是按什么别名/角色发的」）；只给 role 不给 endpoint 的信封不产生（解析不了别名就不发，是发送工具的责任；落盘层 `to.endpoint` 必填 → 空 = 毒丸，§3.4）。三场景：① **别名**（label）——「主库实现」等外号，发送侧折算后落 `inbox/{kernelId}/{type}/`，role 段不出现；② **teams 角色广播**——发给 `planner` 角色 = 发送侧扇出 N 份独立信封（各自 `to.endpoint` = teammate kernelId、`to.role` = "planner"、共享同一 contextId），multicast 不产生「一份文件多人读」，一文件一消息的独占消费纪律不动；③ **无属主角色信箱**（`inbox/planner/...`，谁担任谁读）——唯一需要物理 role 段的场景，但需要订阅概念才有 drain 者，P3 立项时定义（第一段填 role id，GC/排空随订阅模型细化）。role 的注册表（别名→kernelId、角色→teammate 列表）是名字管理，住电话簿（desktop ui-prefs / 未来 CLI 配置，与决策 #4 的 label 不进会话记录一致），不进总线。`{role?}` 目录段 v1/P2 保持空缺：若「扇出 + 别名」够用（预期大概率够），段永空零成本；真出现无属主需求，目录协议不用改——Endpoint 抽象的兑现。

## 3. 目录布局与信封协议 v1

### 3.1 目录布局（已定）

```
~/.insighta/inbox/
  config.json                      # 总线级配置（可选，见 §5.4）
  {endpoint}/                      # session 场景 = kernelId
    {role?}/                       # 预留段；session endpoint v1 不出现
    {type}/                        # handoff | subagent | scheduler | im | ...
      {id}.json                    # pending（唯一入队形态）
      {id}.json.claim-{c}-{ts}-{epoch}     # claimed
      {id}.json.done               # consumed（终态）
      {id}.json.failed             # failed（终态，含 _failure 注记）
      {id}.json.dead               # dead（终态）
```

- 全局根 `~/.insighta/inbox/`：不挂项目，CLI 内核与 desktop 是同一协议的两个消费者（survey §4.9 已定）。
- `config.json` **（已拍板，2026-12-16 Phase 1 落地 + 元培追认）**：总线级开关（per-type 总开关，survey §4.10.4「用户级总开关」）的中立事实源——desktop 的 per-session inbound 偏好仍归 ui-prefs（§5.4），此文件只放**两边都必须读**的最小集合；v1 可不存在（缺省全按 §6.2 默认矩阵）。**Phase 1 实际形态**：`{version:1, enabled:{handoff,subagent}, inbound:{endpoint:{type:ask|allow|refuse}}}` 三键；缺省时 enabled 视为开、未配置的 endpoint+type 视为 **allow**（追认 R-2：缺省 allow 为 Phase 1 姿态）；config 损坏或版本未知时消费降级为 ask（fail-safe）。

### 3.2 Windows 文件系统语义（全程约束）

- **rename 原子性**：同目录（同卷）rename 在 NTFS 上是元数据级原子操作，是状态机独占性的根基。所有状态迁移必须在**同一目录内** rename，禁止跨目录移动（跨卷 = 复制 + 删除，非原子）。
- **目标存在语义按运行时分叉（评审 M2 实测坐实，协议裁决不得依赖「目标存在」信号）**：.NET `File.Move(src, dst)`（无 overwrite）目标已存在 → 抛 IOException；**Node `fs.rename` 遵循 POSIX 语义（libuv `MoveFileExW(MOVEFILE_REPLACE_EXISTING)`），目标已存在时静默替换成功**（Node v22 Windows 实测复现）。两边语义不一致是硬事实，推论：① **竞态裁决的唯一可靠依据 = 源不存在（ENOENT / FileNotFound）**——claim/回收竞争全部以此裁决（§4.2）；② Node 侧「目标存在即跳过」的幂等落位需要显式排他，但排他协调项**不得以 pending 最终文件名创建**（R3-M01：`wx` 哨兵会真实创建零字节文件，消费者扫到即转 dead，与「pending 是唯一入队形态」直接冲突——改用扫描器忽略的独立协调名，发布互斥协议见 §3.7），**rename 成功 ≠ 目标原本不存在**；③ EPERM / EACCES 的真实含义是访问被拒（目标/源被锁），归入短时锁重试，不是「目标存在」。
- **方向 × 错误 → 语义映射**（评审 m3，防机械套用）：

  | 迁移方向 | 错误 | 语义 |
  |---|---|---|
  | pending → claim | 源 ENOENT/NotFound | 竞态落败，跳过该条 |
  | pending → claim | IOException / EPERM / EACCES | 短时锁，退避重试 |
  | claim → done/failed/dead | 源 ENOENT（claim 名已消失） | 处置权已被租期回收夺走，放弃投递（§4.2） |
  | claim → pending（回收） | 源 ENOENT | 已被他人回收或完成，**视为成功**（无需重试） |
  | claim → pending（回收） | 目标已存在 | 不可能（目标 `{id}.json` 是回收方向唯一无唯一后缀的竞争点；若发生 = 他人已回收成功，**视为成功**） |

- **短时锁**：杀毒 / 索引器 / 编辑器可能短暂锁住文件导致 rename 抛 `IOException` / `EPERM` / `EACCES`（.NET IOException 需目标存在性二次检查区分「目标已存在」）。所有 rename 调用带**短退避重试**（建议 3 次 × 100ms）；`ENOENT/FileNotFound` 不重试——那是竞态裁决结果（回收方向例外，见上表）。
- **fs.watch recursive**：Windows（ReadDirectoryChangesW）与 macOS 原生支持；desktop ChannelWatcher 已实现「watch 失败降级 5s 轮询」且降级总成功（`watcher.ts:74-97`），直接复用。**复用范围限定（评审 R3-m07）**：仅限**框架层**（监听生命周期、降级轮询、awaitable initial-scan 语义，`watcher.ts:27-34`）——现有 `scanSnapshot()` 的扫描逻辑**需要重写**：它固定两层遍历（遍历到 type 目录即跳过深层），无法识别 inbox 的 endpoint/type/file 三层语义；以 ChannelWatcher 为参考实现**新的 Inbox 扫描器**，正确处理三层遍历、事件去抖（`watch` 的 burst 事件聚合）、root 目录懒创建（§2.3 出生前目录不存在）等行为差异。
- **路径分隔符**：协议内部（信封 `refs[].path` 除外）一律用 `Path` API 生成；watch 事件 filename 以 `/`、`\` 双向切分归一（`watcher.ts:41` 先例）。
- **BOM 纪律**（主库反复踩坑，AGENTS.md 2026-11-12）：信封读写必须 UTF-8 无 BOM；读取侧剥 BOM 容错（`ReadAllBytesSafe` 同族语义）。
- **watch 事件会丢**：watch 只做触发，**目录扫描才是事实核对**（survey §4.11.3；watcher 降级轮询同哲学）。

### 3.3 信封 schema v1

```jsonc
// ~/.insighta/inbox/{endpoint}/{type}/{id}.json
{
  "version": 1,                          // 协议版本；未知高版本 → 毒丸处理（§4.6）
  "id": "01M9HAJ2H1B2Y2WZR2K6ZE0BJA",    // ULID：时间有序、26 字符 Crockford base32（排除 I/L/O/U）、无连字符（文件名友好）
  "type": "handoff",                     // 大类：handoff | subagent | scheduler | im | ...（§3.5）
  "payloadType": "handoff.v1",           // payload schema 标识（type 自治）
  "payloadVersion": 1,                   // payload 版本整数，随 payloadType 演进
  "to": {                                // 只做校验与审计自包含；路由事实在目录（已定）
    "endpoint": "3f9c2a1b8d4e",          // kernelId
    "role": null                         // 可空；仅审计附注，不参与物理寻址（§2.3 role 三给法——总线只信目录路径，不信信封内 role 声明，R3-N02）
  },
  "from": {
    "kind": "session",                   // session | user | subagent | scheduler | im（external 已随决策 #12 删除）
    "id": "a1b2c3d4e5f6",                // 触发源 ID（session/subagent = kernelId；scheduler/im = 触发器/渠道标识）
    "title": "桌面分析会话"               // 可选展示名；电话簿查询兜底（不承担路由）
  },
  "createdAt": "2026-12-10T16:44:51+08:00",
  "summary": "完成 inbox 信封协议草案，待评审",   // ≤200 字符，超长发送端截断
  "body": null,                          // 可选内联短文本 ≤8KB；handoff 类省略（走 refs）
  "refs": [                              // 可选指针数组 ≤16 条
    {
      "name": "handoff-doc",
      "kind": "file",                    // file | session | artifact
      "path": "D:/proj/docs/handoff.md", // kind=file 时必填，绝对路径
      "sessionId": null,                 // kind=session 时二选一：sessionId（可回放）或 reference（仅可打开）
      "reference": null,                 // 绝对路径形态；语义对齐 agent-invocation-design.md:103-108
      "description": "契约变更清单"       // 一句话，唤醒文案拼装用
    }
  ],
  "contextId": "01JCXW2M4N6P8R0T2V4X6Z8C2F", // 协作链 ID（A2A contextId 思想，survey §4.9.1）：链首消息生成，回信沿用；防环按链计数
  "replyTo": null,                       // 本消息若为回信，指向原消息 id
  "delivery": "passive",                 // 发送方意图：wake | passive；可选（评审 B-M3）——缺省时按 §6.2 type 默认矩阵
  "payload": { }                         // type 自治；调度器不透明透传（已定）
}
```

### 3.4 逐字段定义与约束

| 字段 | 必填 | 约束 | 校验失败处置 |
|---|---|---|---|
| `version` | 是 | 整数，当前 `1` | ≠1 → 毒丸 `schema_invalid`（§4.6）：>1 是版本代差，<1/非整数是畸形 |
| `id` | 是 | ULID，全局唯一，幂等键；**规范大写**（Crockford Base32，26 字符，首字符 `0-7`，完整 128 位范围、拒绝溢出值——26 位 Base32 可表达 130 位，R3-N03） | 格式非法 → 毒丸 |
| `type` | 是 | **规范小写 ASCII 路径段词法**：限定长度、排除 Windows 保留设备名（含扩展名形式）与路径不安全字符（R3-m02，借鉴 `SessionPathGuard` 白名单原则）；词法合法但未注册的 type 才适用前向兼容（按 §5.2 保守默认处理，不毒丸） | 空 / 词法非法 → 毒丸 |
| `payloadType` | 是 | 字符串，约定形 `{type}.v{n}`，与 `payloadVersion` 一致（R3-N01）；已注册 type 必须满足 §3.5 注册表约束 | 空 → 毒丸 |
| `payloadVersion` | 是 | 非负整数 | 非法 → 毒丸 |
| `to.endpoint` | 是 | 与**所在目录段一致**；不一致 → `failed(target_mismatch)`（`to` 校验职责的唯一实例） | — |
| `from.kind` | 是 | 枚举：`session` \| `user`（决策 #10） \| `subagent` \| `scheduler` \| `im`（`external` 已随决策 #12 删除） | 非法 → 毒丸 |
| `from.id` | 是 | 字符串；约定形——session/subagent = kernelId（Insighta）或外部子代理标识（pi GUID / invocationId，随决策 #12 落定）；scheduler/im = 渠道标识，约定形 `channel:identifier`（如 `feishou:ou_abc123`，可审计 + 可做 per-channel 限流键）；排除含路径不安全字符的回落值（评审 R2-F7） | 空 → 毒丸 |
| `createdAt` | 是 | ISO 8601 含时区偏移 | 非法 → 毒丸 |
| `summary` | 是 | ≤200 字符（超长发送端截断） | 接收端读到超限 → 毒丸（与 body 同理防直写，评审 m4） |
| `body` | 否 | ≤8KB，超限**发送端即拒**（写盘前校验；Claude 同款，survey §4.9.1） | 接收端读到超限 → 毒丸（防直写） |
| `refs` | 否 | ≤16 条；`kind=file`/`kind=artifact` 需 `path`（工件绝对路径）；`kind=session` 需 `sessionId`/`reference` 至少其一 | 超限 → 毒丸 |
| `contextId` | 是 | ULID；链首生成，回信沿用 | 空 → 毒丸 |
| `replyTo` | 否 | 消息 id | — |
| `delivery` | 否（评审 B-M3：缺省 → §6.2 type 默认矩阵） | `wake` \| `passive`；**显式声明了非法值**才毒丸 | 非法 → 毒丸 |
| `payload` | 是 | 对象（可为空对象） | 非对象 → 毒丸 |

**持久化身份三绑定（评审 R3-M03，P0 阻塞）**：持久化身份由**目录 endpoint、目录 type、文件名 id 三元组**确定，信封对应字段必须与三者逐一匹配——仅校验 `to.endpoint` 与目录一致不够（R3 反例表：`handoff/A.json` 声明 `id=B` → 幂等键/审计/replyTo 分裂；声明 `type=followup` → 错误享受恒 allow；`im/A.json` 声明 `type=handoff` → 绕过 §5.5 IM 纪律；`subagent/A.json` 声明 `payloadType=handoff.v1` → 用错载荷解释器；同 ULID 大小写变体 → 文件系统与内存判重不一致，Windows 默认大小写不敏感）。裁决：`id`/`type` 不一致 → `dead(schema_invalid)`；`endpoint` 不一致 → 沿用 `failed(target_mismatch)`；§5.2 的 IM union 判据同步把**目录 type** 纳入（路由事实源，不止信封内字段）。准入、路由、幂等、失败处置和审计必须指向同一条消息。

**尺寸上限汇总**：`body` ≤8KB、`refs` ≤16 条、信封整文件 ≤64KB（发送端即拒，超限引导改走 refs 指针——不变量 1 的硬闸）。计数口径（R3-N03）：字符按 Unicode 码点计，KB = 1024 字节。**【建议，待拍板】**：64KB 总限值与 per-endpoint pending 积压上限（建议 32 条，发送端预检 + 接收端 `failed(over_limit)` 兜底竞态）。**消费者内部元数据独立限额（R3-m04）**：`_attempts`、`_failure` 等消费者生成的内部状态元数据不占用业务信封额度，受独立上限约束；发送方**禁止提供**保留的内部字段（直写伪造成内部状态 = 毒丸）；合法满尺寸信封经回滚追加 `_attempts` 后不得因超限被误判毒丸（R3-T13）。

**`refs` 引用两态（已定语义，survey §4.9.2 第 7 条）**：`sessionId`（可回放，对齐 `SubagentInvocationResult.SessionId`）与 `reference`（仅可打开，对齐 `SessionReference`，agent-invocation-design.md:103-108）。消费方分流与主库一致：有 `sessionId` 可进结构化回放管道；只有 `reference` 最多提供「打开原始文件」入口，**不得送进结构化回放**。两者同时出现时以 `sessionId` 优先，`reference` 降级为附注。

**可回放承诺限定 Insighta 来源**（评审 R2-F1，Major）：`SubagentInvocationResult.SessionId` 对 pi adapter 同样有值（pi 体系标准 GUID，`CliPiSubagentAdapter.cs:199`），但 pi 会话文件**不可被 Insighta 结构化回放管道解析**（agent-invocation-design.md:99）——「sessionId = 可回放」只对 **Insighta 来源**（12 位 kernelId 形状）成立。分流规则补充：① origin 判别按 `sessionId` 形状（`^[0-9a-f]{12}$` = Insighta kernelId → 可结构化回放；带连字符 GUID = pi 体系 → 禁入结构化回放，一律走 `reference` 打开）；② 更稳妥的外显方案：`subagent.v1` payload 携带 `adapterKey`（与决策 #12 联动）；③ subagent 完成通知信封（§3.6 示例二）若来自 pi 后台子代理，refs 不得按示例二的「sessionId 优先」规则消费。

### 3.5 type 注册表

| type | 语义 | payloadType 约定 | 首发版本 |
|---|---|---|---|
| `handoff` | session-to-session 工作移交 | `handoff.v1` | P2-① |
| `followup` | 用户向自己正在跑的会话追加任务（`from.kind="user"`，决策 #10；消费点 = stop 边界，§8.4b） | `followup.v1` | P2-② |
| `subagent` | 后台子代理完成通知（payload = `SubagentInvocationResult` 瘦身引用，survey §4.8） | `subagent.v1` | P2-② |
| `scheduler` | 定时/预授权触发 | `scheduler.v1` | P2-④ |
| `im` | 外部渠道消息 | `im.v1` | P2-③ |
| 未知 type | 见 §5.2 保守默认；不毒丸（协议前向兼容） | — | — |

新增 type = 新增 payloadType + 默认矩阵条目，**无需 desktop 发版**（信封/载荷分离已定，survey §4.9）。payload 结构由各 type 立项时定义，本文件只管信封。

### 3.6 完整示例

**示例一：handoff 去程**（会话 A → 会话 B，桌面分析 → 主库实现）

```jsonc
// ~/.insighta/inbox/3f9c2a1b8d4e/handoff/01M9HAJ2H1V2TTV34ADH4W6JCZ.json
{
  "version": 1,
  "id": "01M9HAJ2H1V2TTV34ADH4W6JCZ",
  "type": "handoff",
  "payloadType": "handoff.v1",
  "payloadVersion": 1,
  "to": { "endpoint": "3f9c2a1b8d4e", "role": null },
  "from": { "kind": "session", "id": "a1b2c3d4e5f6", "title": "桌面分析会话" },
  "createdAt": "2026-12-10T16:44:51+08:00",
  "summary": "MCP OAuth 设计已定稿，请按文档落地 CLI 侧",
  "body": null,
  "refs": [
    { "name": "handoff-doc", "kind": "file", "path": "D:/proj/docs/mcp-oauth-handoff.md", "description": "含验收标准与范围边界" },
    { "name": "design-context", "kind": "session", "sessionId": "a1b2c3d4e5f6", "description": "设计讨论全程，可回放检索" }
  ],
  "contextId": "01JCXW2M4N6P8R0T2V4X6Z8C2F",
  "replyTo": null,
  "delivery": "passive",
  "payload": {
    "allowWriteGlobs": ["src/InsightaAI.Agent/**", "docs/**"],
    "forbidWriteGlobs": ["tools/observability/**"],
    "shellAllowed": ["dotnet", "git"]
  }
}
```

**示例二：subagent 完成通知回信**（后台子代理 → 父会话，`replyTo` 指向委托时的消息）

```jsonc
// ~/.insighta/inbox/a1b2c3d4e5f6/subagent/01M9HB3HYB0ACWMPNE3ABTCEZM.json
{
  "version": 1,
  "id": "01M9HB3HYB0ACWMPNE3ABTCEZM",
  "type": "subagent",
  "payloadType": "subagent.v1",
  "payloadVersion": 1,
  "to": { "endpoint": "a1b2c3d4e5f6", "role": null },
  "from": { "kind": "subagent", "id": "7e8d9f0a1b2c", "title": "researcher" },
  "createdAt": "2026-12-10T17:03:12+08:00",
  "summary": "调研完成：3 份对比材料已入 artifacts，结论一句话见正文",
  "body": "三家框架的 stream 事件词汇对照完成，关键差异在 tool call id 解析策略。",
  "refs": [
    { "name": "report", "kind": "file", "path": "D:/proj/artifacts/inv-4f2e/report.md", "description": "完整报告" },
    { "name": "child-session", "kind": "session", "sessionId": "7e8d9f0a1b2c", "reference": "D:/insighta/sessions/7e8d9f0a1b2c", "description": "子代理原始历史" }
  ],
  "contextId": "01JCXW2M4N6P8R0T2V4X6Z8C2F",
  "replyTo": "01M9HAJ2H1V2TTV34ADH4W6JCZ",
  "delivery": "wake",
  "payload": {
    "status": "completed",
    "childSessionId": "7e8d9f0a1b2c",
    "invocationId": "4f2e8a1c9d3b",
    "tokenUsage": { "inputTokens": 15230, "outputTokens": 4210 }
  }
}
```

### 3.7 写方原子性纪律（已定：tmp + 同目录 rename）

1. 写 `{id}.json.tmp-{writer}-{ts}`（同目录、同卷——**这是原子性的前提**；ts = epoch 毫秒十进制，writer 词法 `[a-z]+`，评审 m2）。
2. 落位 = 无覆盖语义的 move-to-if-absent：目标已存在 → **跳过并返回「目标已存在」事实**（v1 写死跳过，比对留 P3——OpenClaw sentBeforeError 的文件总线等价，survey §4.9.2 第 3 条；评审 m8）。**发布结果必须区分四态（R4-M07）**：`published`（成功）/ `target_exists`（查实同 id 发布记录，返回已发送事实）/ `source_vanished`（tmp 在发布前消失**且无任何同 id 发布记录**——不得谎报「已发送」，按发送失败处理）/ `io_failed`（文件系统错误）。「源消失」与「已发送」混同会让发送方以为送达，而实际没有任何信封存在。
3. **幂等预检覆盖全状态族**（评审 M1）：同 id 的任意状态文件 `{id}.json` / `{id}.json.claim-{c}-{ts}-{epoch}` / `{id}.json.done` / `{id}.json.failed` / `{id}.json.dead` 任一存在即视为已发送——消息被 claim 后源名已变，只查精确名 `{id}.json` 会让重发落出第二份 pending。
4. **幂等键作用域与全局查找（评审 R3-M02 → R4-M07 修订，P0 阻塞）**：幂等键 = 信封 `id`，作用域为**全局**；但状态族文件天然散落在 `{endpoint}/{type}/` 目录树下——**全局作用域必须落实到查找实现**：或维护**可恢复的全局 id 索引**（独立于状态族文件，GC 随终态清理），或在幂等临界区内做**明确的全域查询**（遍历全部受保护 endpoint/type 的状态族）。walkthrough 曾以「目标目录局部查找」展示此步（R4-M07 指正），语义漂移不许可：同 id 先发 B 后发 C，局部查找会两次放行，产生第二份信封。所有影响查找结果的状态迁移（claim/回收/终态化/GC）与查询**共享同一互斥保护**协调。只有**查实已有同 id 发布记录**才返回「已发送」事实。
5. **检查与提交之间的竞态窗口（R3 时序）**：两写方先后预检均空 → 期间第三方将首份 claim → 后者无覆盖发布仍成功 → 同 id 一份 claim + 一份 pending 并存。单步无覆盖移动只保护单个目标文件名，而协议在多个文件名之间迁移——对同一幂等键，发布方须在**跨进程互斥保护**（§3.7 互斥原语，id 键）下完成「全域复查 → 发布」临界区，并与可能改变复查结果的状态迁移协调；重复发送不得产生第二份可消费实例；该保证持续至幂等记录被 GC 清理为止。
6. 发送前校验（尺寸/必填/ULID 生成）全部发生在 tmp 写出之前；**写成功才算发送**（磁盘满 → 发送端收到错误，什么都没发——Claude 纪律，survey §4.9.1）。
7. 禁止：先建空文件再填内容、跨目录写入后移动、直接覆写已存在的信封。

**落位原语与既有资产**（评审 M5；M4 修订）：CLI 侧**不得**手搓 tmp+Move（主库 `AtomicFile.cs` 类注释明令；且其 `Replace` 走 `File.Move(overwrite: true)`，静默覆盖语义与信封落位相斥，**不可复用**）——新增 `AtomicFile.MoveIfAbsent` 原语：复用 `FileIoRetry` + finally 清理 + BOM/编码纪律，仅去掉 overwrite。**重试谓词必须排除 `FileNotFoundException`**（评审 B-M4：.NET 中它是 `IOException` 子类，`FileIoRetry` 现有 catch 会把竞态落败误重试 5 次；必须分流为立即返回「竞态落败/已存在」）；重试预算沿用 `FileIoRetry` 现状（§3.2 的 3×100ms 为参考上限，两处取一对齐即可）。

**发布互斥协议（评审 R3-M01，P0 阻塞；取代原 wx 哨兵方案）**：任何写方**不得以 pending 最终文件名创建占位文件**——Node `wx` 会真实创建零字节文件，发布竞态时序（T2 建 `wx` 占位 → T3 消费者扫到合法名称的零字节 pending → T4 解析失败转 dead → T5 rename 落位，同一 id 同时存在 `.dead` 与 pending；写方 T2 后崩溃则合法消息永不发布，后续重发又被幂等拦截）。协议约束：① 排他协调项必须使用**扫描器明确忽略的独立名称**（不入 §4.1 状态族，独立词法前缀族）；② 完整信封仅在发布操作成功时**首次**以 pending 名称可见；③ Node 与 .NET 须共同遵守同一发布互斥协议，并定义协调项的崩溃释放机制（GC 清扫，§9）。

**互斥原语（伪代码推演 W2 → R4-M04 实测重写，P0 定形）**：本设计有三处「须跨进程互斥」的要求——发布临界区（R3-M02，同上）、claim 回收/重建临界区（R3-M04/§4.3）、会话历史写权（R3-M06/§7.2）——v1 必须定形**一个统一的跨进程互斥原语**，三处指向同一实现，禁止各自手搓（漂移即竞态）。**键分两轴**：信封级操作（发布/认领/回收/终态化/GC）以**信封 id** 为键；会话历史写权以 **kernelId** 为键（轴不同但原语同一）。

**锁文件族形态已被实测否决（R4-M04）**：原倾向「`{id}.json.lock-{holder}` + 存在性互斥 + 超龄 GC」在 Windows NTFS + Node 22.19.0（libuv 1.51.0）上探测失败——① 6 进程对同名路径 `wx`：1 成功 5 EEXIST（**只解决首次创建竞争**）；② 同 6 进程改用不同 holder 后缀：**6 个全部成功（后缀变体直接击穿互斥——锁名含持有者身份的设计在此形态下不成立）**；③ A 保持 `wx` 句柄打开，锁路径被移走后 B 以原名创建：**B 成功、A 句柄仍有效（文件句柄与路径名解耦，「存在即持有」不成立）**；④ .NET 以 `FileShare.None` 持有期间 Node 尝试 `wx`/`r+` 打开：EEXIST/EBUSY，释放后恢复（**OS 级句柄锁的跨运行时互斥有效**，见 libuv win/fs.c 的共享删除语义）。结论：**文件存在性 + 超龄 GC 不能作为统一互斥原语**——长时间等待的合法持有者与崩溃残留无法只靠年龄区分，且「先核对后删除」的两步释放会误删新持有者的锁。

**P0 选型（2026-12-15 元培拍板采纳，实验定稿）**：**统一互斥原语 = 固定协调文件 + `LockFileEx` 字节区间锁**（全文件区间、`LOCKFILE_FAIL_IMMEDIATELY | LOCKFILE_EXCLUSIVE_LOCK`），每个规范键一个固定竞争文件（零字节初始化，内容不承载业务），持有者显式 `UnlockFileEx` 释放或进程退出由内核兜底；Node 侧经 **koffi 原生绑定**调 `kernel32.LockFileEx` 对齐同一语义（Electron 支持原生模块）。**实验依据（2026-12-15，`D:\test\w2-lock-experiment`，20/20 通过，报告见该目录 `EXPERIMENT-REPORT.md`）**：① 跨运行时互斥双向成立（.NET↔Node 持锁互探 E1/E2a/E2b）；② 四类故障全过——强杀持有者锁立即干净释放无残留（E3）、活持有者竞争者按年龄永不误取（E4）、同毫秒归还重取成功（E5a）、并发竞争恰一胜者（E5b）、写半截被杀后锁照常可取（E6a/b）；③ `LockFileEx` 与 `FileShare.None` 独占打开互为有效检测（E2c/E2d 双向），**检测协议（EBUSY/共享冲突）仅作降级兼容面**——libuv 不暴露 share mode，Node 无法持「独占打开」锁，持锁语义必须统一到 LockFileEx。**实现红线**：open 用共享模式（.NET `FileShare.ReadWrite` / `CreateFileW` share=rw），互斥完全由区间锁承载——**混用 FileShare.None 打开会把「打开」也变成门槛**（实验第一轮已踩）；**禁止运行中按路径替换协调文件**。**「超龄 GC 清锁」机制随拍板整体取消**——锁文件不设年龄回收，持有者死活由内核作证；文件存在性 + 超龄 GC 仍维持否决记录（上文），普通 `wx` 不是该锁。

**持有纪律（R4-M04）**：① holder 标识仅作诊断，**不参与互斥裁决**——所有权由 OS 管理，持有者显式释放或退出后接管；② 禁止按年龄删除活锁（活锁保护 = OS 句柄 + 持有者心跳，非文件年龄）；③ 禁止「先核对、后删除」两步释放他人锁；④ **锁顺序固定**：kernelId 锁在前，同批多个 id 锁按 id 规范序获取；⑤ **不得持有 id 锁等待审批、子进程或 kernelId 写权**（发布临界区只含文件操作；**2026-12-16 修订 R-3，元培追认**：信封发布的目标/发送方存在性校验允许在锁内执行 SQLite 快速读——换取与 DeleteSessionAsync 的互斥、避免校验后目标被删的 TOCTOU 窗口；慢资源等待仍然禁止。原「§10.1」为悬空引用，内容实在本节）；⑥ 原语**不可重入**——回收类函数拆为「负责取锁的入口」与「已持锁的回收操作」两个签名，GC 调后者，防止同线程死等自己（walkthrough §4 曾犯此错，R4-M04 指正）。

## 4. 消费状态机

### 4.1 状态与迁移（survey §4.10.2 展开）

```
                    写方 tmp+rename 落位
                          │
  {id}.json  ─────────► pending（唯一入队形态）
      │                     │
      │ claim rename（先到先得，唯一处置权）        │ 回收（租期过期，任一消费者可执行）
      ▼                     │◄────────────────────┘
  {id}.json.claim-{c}-{ts}-{epoch}  │
      │                     │
      ├─ rename → {id}.json.done     已投递（终态）
      ├─ rename → {id}.json.failed   投递失败（终态，含 _failure）
      └─ rename → {id}.json.dead     死信（终态，人工/半自动处置，绝不自动重放）
```

- **pending**：唯一可投递形态；目录扫描只认 `{id}.json` 精确名。
- **claimed**：`{id}.json.claim-{c}-{ts}-{epoch}`。consumer ∈ {`desktop`, `cli`}（未来 `daemon`/`imgw`），词法 `[a-z]+`；ts = epoch 毫秒十进制，为认领时刻（消费器本地时钟，同机共享时钟，无跨机问题）——租期解析只依赖文件名，不依赖 mtime（评审 m2）。**认领令牌与代次（评审 R3-M04 → R4-M05 修订，P0 阻塞）**：认领名 = `{c}-{ts}-{epoch}`——consumer、**只采样一次**的 UTC 毫秒 ts、**每次认领新生成的唯一代次**（ULID/随机后缀）；**ts 只承担计龄，不承诺代次唯一**——同毫秒内归还再认领、或时钟前跳触发回收后校回旧值，都会让 `{c}-{ts}` 重复（R4-M05 反例），epoch 消除之。**所有比较认领令牌的场合（Held 回调、回滚、确认、done 改写）都必须比较完整代次**，不得只检查同名路径存在；**回收函数必须在 id 锁内复核：当前代次 + 到期条件 + 终态 + 接收记录（§4.2 W3）**，时间异常（回拨/前跳）时**保留 claim 并告警**，不做回收——年龄只触发复核，不证明上一代没有投递。**独占性来自源文件唯一**：所有 claim 竞争者 rename 的都是同一个 `{id}.json`，先到者得，其余见 ENOENT 即落败——destination 名不同不影响裁决（§3.2 方向映射表）。
- **done/failed/dead**：终态保留审计（不变量 6）。GC 只清 done（§9）。

### 4.2 认领与租期

- **认领动作**：`rename({id}.json → {id}.json.claim-{c}-{ts}-{epoch})`，成功者获唯一处置权；带短退避重试（§3.2 Windows 短时锁），ENOENT/NotFound 不重试（已被别人拿走）。
- **租期**：**10 分钟（已拍板，2026-12-16 Phase 1 实现采纳 + 元培追认 R-1）**。判定依据 = 文件名内嵌 ts（不依赖 mtime，免杀软 touch 干扰）。**时钟源纪律（评审 R3-m06；伪代码推演 W1 修订表述）**：ts 使用 UTC epoch（毫秒，同机消费者共享同一时钟域，无跨机问题）；**跨进程租期判定唯一权威 = 文件名内嵌 wall clock ts**——单调时钟锚点仅作消费者本地补偿（防本机 wall clock 回拨导致持有者误判自身租期），**不构成第二判定器**：本地持有者与回收方对同一 claim 判定不一致时，以 wall clock ts 为准。写入信封的 `createdAt` 等时间戳仍为 UTC wall clock（含时区偏移，人类可读优先）。过期后任一消费者可 `rename(claim → {id}.json)` 回收回 pending——同样先到先得。
- **丢失处置权**：原持有者完成投递时其 claim 名已不存在（被回收）→ rename 落败即放弃投递。已知残余窗口（两条路径对称，评审 m11）：① desktop 路径——持有者被回收后仍可能 spawn 唤醒 run（已过 spawn 前复查点）→ 双执行；② CLI 注入路径——注入已完成但 done 落败/持有者崩溃 → 租期回收 → 下轮 resume 双注入（投递≠执行的重复注入，低害）。缓解：租期（10 分钟）≫ 单次投递动作时长（裁决 + spawn/注入组装秒级）。**done 确认点 = 目标会话已成功接收该消息（评审 R3-M05，P0 阻塞；修订原「spawn 成功且 run.started 观测 / 注入组装完成」）**：原时机存在不可恢复的消息丢失窗口——desktop 观察 `run.started` 即改 done 后进程被杀、或本轮输入落盘失败；CLI 注入文本组装完成即改 done 但在 `AddMessageAsync` 前崩溃——两种情况都产生终态审计记录而目标历史无对应内容，租期回收无从恢复（实证锚点：`RunApplication.cs` 的 `run.started` 发出先于 LLM 历史获取与 `RunStreamAsync`；`Agent.cs` 的持久化回调与 `AgentUserPromptEvent` 在输入追加完成后才发）。新契约：① desktop 以**关联本批信封 id 的输入持久化成功**为确认点，CLI 以**对应 SystemInjection 实际追加并持久化成功**为确认点；组装完成与 run.started 仅表示投递进行中（不标 done，标 in-flight 视图态）；② 确认结果未知时**先核对接收记录**，明确未接收才重投；③ 批量投递的信封 id ↔ 目标 `Message.Id` 关联方式须明确定义，允许使用独立投递记录（不修改 §11 #4 的会话记录契约）；④ **批量原子性（伪代码推演 W3 → R4-M06 修订）**：批量投递以**批为原子确认单位**——部分成员持久化失败则整批不确认（保持 claim/pending，不耗 `_attempts`），禁止「半批 done」；投递记录中的信封集合与接收记录实际写入的集合必须一致（审计可对账），这也是 M12「保留消息边界」在消费侧的必然推论；⑤ **批次接收记录 = 逻辑提交点，各信封的 done 文件只是可恢复的状态投影（R4-M06）**——逐信封的两次独立 rename 之间存在可观察崩溃窗口（A.done 后崩溃、B 仍 claim），回收若只看 `_attempts` 会把 B 恢复成 pending 造成已持久化消息重复投递；`SessionManager` 先追加消息再更新索引的顺序（`SessionManager.cs:34-38`）进一步说明「调用失败 ≠ 未接收」。恢复纪律：投递前固定 batchId、成员信封 id、目标与预分配的 `Message.Id`，由**持有会话写权的 run 写入能核对完整成员的接收记录**（一批一个逻辑提交点）；崩溃恢复时**先查接收记录对账**——已接收成员只补齐 done 终态、确证未接收才回滚 pending、**结果未知保持待对账**（不重投、不转 failed），GC 与租约回收遵守同一顺序。

### 4.3 明确失败立即回滚 vs 崩溃靠租期（survey §4.11.2）

- **明确失败**（spawn 失败、权限拒绝、裁决失败）：消费者**立即**回滚 pending，不等租期——失败是即时的，恢复也应即时。**第三方迁移保护（评审 R3-m05）**：写方在尝试期间遇到**任何意外状态迁移**（目标名意外存在/消失、内容与预期不符），放弃自身写意图 → 重新评估当前实际状态 → 明确发起新的处置；必须避免覆盖或混叠第三方的迁移，消除「到期终止场景先改写、后放弃导致状态退化」（如旧 claim 已被回收重建后，残留 tmp 落位复活旧态）的可能性。消费者产生的中间临时文件必须放置于**专用的临时词法命名空间**（独立于 §4.1 状态族与 §3.7 协调名族，扫描器/回收器明确识别）。**状态机权威定义**：完整迁移表（全状态 × 全事件 × 竞态裁决）作为规范性产物单独成节（见 §10 尾注），本节与 §4.2/§4.4 的文字描述以其为准。
- **回滚必须携带尝试计数**（评审 M3：无记数载体的「回滚重试一次」会在多消费者下无限循环，且每次即时回滚恰好绕过租期）：回滚 = 信封改写追加 `_attempts` 注记（`{"_attempts": n}`，claim 独占态下 tmp+rename 原子改写）→ `rename(claim → {id}.json)`。`_attempts ≥ 2` 不再回滚，直接转 `failed(spawn_failed)`。
- **失效持有者不得重建 claim（评审 R3-M04，P0 阻塞）**：原「改写 claim → rename 回 pending」的两步回滚存在复活竞态——R3 时序：消费者 A 改写好 tmp 后暂停 → 租期过期 B 回收旧 claim 并重新认领为新 claim → A 恢复，将 tmp rename 到旧 claim 名（此步的源是 tmp，旧 claim 只是目标名，**旧 claim 消失不会产生 ENOENT**，§4.2 的「旧 claim 消失即失去处置权」判据在此失效）→ A 把重新出现的旧 claim 回滚为 pending → 一份新 claim + 一份 pending 并存，超出文档已接受的租约重复执行窗口。约束：① 所有**可能重建 claim 名称的操作**必须与回收、删除共享互斥保护，并在保护范围内核验当前认领令牌；② **已失去处置权者不得创建、覆盖或恢复旧 claim**；③ 实现路径二选一：将尝试次数纳入状态名称（如 `{id}.json.claim-{c}-{ts}-{epoch}` 认领态回滚直接 `rename(当前claim → pending)` 单步迁移，改写动作以目标名已存在时的 ENOENT 竞态裁决保护），或 tmp 改写后先核验当前 claim 名仍为自己令牌再落位。
- **崩溃**（消费者进程死亡，无人回滚）：只能靠租期过期后由其他消费者回收。
- 两种路径最终都回到 pending（`_attempts < 2` 时），幂等键仍是 id（§3.4）。

### 4.4 failed 落盘形态（survey §4.11.1）

- **迁移是单步 rename**（评审 M4；B-M2 统一双入口）：`failed` 有两个入口——**裁决类**（毒丸外的 target_absent/target_mismatch/refused）从 pending 直接 `rename(pending → failed)`（无需先 claim，竞态由 ENOENT 吸收）；**执行类**（spawn_failed）从 claim `rename(claim → failed)`。dead 一律从 pending 单步（§4.6）。禁止「先写终态文件、再删 claim」的两步实现（中间态 `failed` 已落盘 + 孤儿 claim 并存时，GC 的 claim 清扫会把孤儿 claim 回收成 pending，已终态的消息二次投递）。
- **`_failure` 注记在 rename 后 best-effort 补写**（tmp+rename 原子改写终态文件）：崩溃最多丢注记——信封全文在、终态名已脱离扫描视野，可审计性不受损。
- 终态文件形态 = 原信封全文 + `_failure` 注记（存在时）：

```jsonc
{
  // ...原信封字段不变...
  "_failure": {
    "code": "target_deleted",          // 枚举见 §4.5
    "detail": "session deleted before delivery",
    "at": "2026-12-10T17:05:00+08:00",
    "consumer": "desktop"              // 处置者（审计）
  }
}
```

### 4.5 `_failure.code` 枚举

| code | 触发 |
|---|---|
| `target_absent` | kernelId 无会话记录（出生前投递） |
| `target_deleted` | 会话删除联动（§9「会话删除/归档联动」条目） |
| `refused` | inbound=refuse（§6.1） |
| `target_mismatch` | 信封 `to.endpoint` 与目录段不一致 |
| `schema_invalid` | 毒丸（必填缺失/类型错/未知高 version/尺寸超限防御命中） |
| `spawn_failed` | **消费动作**（desktop 唤醒 spawn / CLI 注入组装，评审 R1-m3 泛化）失败且 `_attempts ≥ 2`（§4.3；首次失败回滚 pending 重试） |
| `over_limit` | 接收端 pending 积压超上限（兜底竞态） |
| `unknown` | 兜底（保留 detail） |

> 评审 m10 删除原 `lease_lost` 项：处于「认领被回收后无法完成」状态的主体已失去 claim（无可 rename 的源），协议中不存在能合法写入该 code 的主体；持有者重获消息后走常规 `spawn_failed` 路径。

### 4.6 毒丸处理（survey §4.9.2 第 9 条）

无法解析 / 必填缺失 / 未知高 version → `dead`（`schema_invalid`），记日志 + UI passive 点亮；**不 crash、不重试、不自动重放**。**判定时序与失败元数据（评审 R3-m03）**：解析失败、必需字段缺失、无法路由等**早期失败在状态转换前判定，直接落终态，不经过 pending**（接收者从 tmp 读或扫描中发现即判，无需先置 pending 再转 dead）；区分**毒丸（仅格式性缺陷：schema/词法/版本代差）与其他失败原因**（安全拒绝、目标缺失等），失败原因记入 `_failure` 元数据；存在未处理异常或第三方额外写入时，**以单步移动到已知终态名优先**（§4.4 禁止两步实现的同款纪律）。未知高 version 不走 `failed`：它不是投递失败，是版本代差，留 dead 供人工判断是否升级消费端。

**dead 落盘形态**（评审 m6）：`rename(pending → {id}.json.dead)` 原字节原样保留——毒丸可能根本不可解析，**消息 id 必须从文件名主名机械取得**（`{id}.json` → `{id}.json.dead`），绝不依赖内容。可解析时 best-effort 补写 `_failure`（code=`schema_invalid`）；不可解析时终态名即全部信息。

## 5. 权限模型

### 5.1 触发源信任等级（survey §4.10.3，已定）

```
im（外部输入，最低） < session（对等，中） < scheduler（用户预授权） ≈ subagent（父授权传递）
```

### 5.2 准入裁决 = 交集原则（已定）

- 最终投递裁决 = **触发源权限 × 目标会话 inbound 策略取交集**，任何一侧收紧即生效。
- **未知 type 的保守默认**（协议前向兼容）：delivery 默认 `passive`、inbound 默认 `ask`（宁可 Held 不可误唤醒；注意 ask 只在发送端**显式声明 wake** 时产生「通知人」动作，默认 passive 仅点亮，评审 B-N5）；im 来源的未知 type 一律 `refuse` 处置（`failed(refused)`）——im 是最低信任档，不进入「通知人批准」通道。
- **「im 来源」的判定键 = union**（评审 B-M5，防单键绕过）：`type == "im" || from.kind == "im"` 任一命中即触发 im 纪律（§5.5），fail-safe。
- **信任假设声明**（评审 B-M5）：im 信封的唯一合法写方是受信网关（desktop/CLI 侧 im 集成）；信封的 `type`/`from.kind` 是**声明不是凭证**——明文落盘可审计的威胁模型下，直写伪造的 im 信封与伪造的 session 信封都只是「可审计的恶意输入」，防线在准入门（§5.2/§5.5）与标注（§5.5），不在字段真实性。
- **信任锚边界（伪代码推演 H2）**：总线的信任锚是**「本机内核写出」而非「顶层会话写出」**——内部子代理与主会话共用同一内核、存储与权限链（`SecurityPolicyHook` 保留），其以 `from.kind="session"` 写出的信封（含 handoff 到任意会话）同属可信域；#13 的凭证校验约束的是 `subagent` 声明与父关系的**匹配**，不是禁止子代理使用 session 身份。该边界在跨机器场景（P3）失效——届时需引入写方签名或网关认证，v1 不做。
- **回信可达性与收件资格（R4-M10，P1 阻塞）**：H2 的信任假设**保留**，但**可信 ≠ 可达**——**收件资格单独以「可被消费的主会话」为准**：内部子会话按 #14 无排空点、按 §1.3 不可被 `run --session` resume、不出现在 desktop 列表（三态恒 cold），其记录存在不构成回信目的地——若仅检查 SessionExists，B→C 的回信永久滞留。约束：① 内部子会话作为信封来源时是**审计信息**，**不得因此成为默认回信地址**；② v1 对无可达回程的 handoff：**只通知人**（inbox_received + 「发送方无回程」标注），或由**受信宿主在发送时明确指定已授权的父会话**为回信地址（显式授权，非推断）；③ **回信目的地逐条从原信封解析**（replyTo 引用原消息 id、收件人取原 `from`），**禁止批次级固定回信地址**——A、C 来源合并投递给 B 时，B 的回信各回各链（T14 扩展：含一个无回程的子会话来源，验证不串址）。**H2 的权限边界（R4-M10 同步澄清）**：「本机内核写出」是部署信任假设，**不能在明文文件上证明具体输入面**——即使允许内部子代理发普通 handoff，是否可发仍由宿主按工具能力与决策 #2 发前确认决定，**不能据此获得 #2 发前确认或 #10 用户身份的豁免**；受信用户输入的 `delivery` 须由宿主确认，不能依赖信封上可自行填写的字段（walkthrough 曾把原始 delivery 当动作依据，R4-M08/M08 同源指正）。若允许持有 handoff 发送能力的内部子代理申请显式 wake：#13 能保证的只是 `subagent` 类别的父子关系匹配，**不承诺阻止一切子代理触发其他会话**——此残余风险显式接受并文档化，而非隐含在「可信域」一词里。

### 5.3 payload 权限字段只收紧不扩大（已定，survey §4.10.3）

- `allowWriteGlobs / forbidWriteGlobs / shellAllowed` 仅作**收紧声明**：与目标会话既有策略求交后生效，绝不允许扩大边界；CLI 唤醒 run 的 `--permission-policy` 推导不得借 payload 提权。防权限洗白（不变量 3）的总线版表述。
- 语义细则：`allowWriteGlobs` = 与目标允许面求交；`forbidWriteGlobs` = 追加禁止面；`shellAllowed` = 与目标既有 shell 白名单求交。缺席字段 = 不收紧。
- 调度器（desktop 传话员）**不解释**这三个字段，只透传；解释与执行在 CLI 侧策略装配。
- **v1 处置写死**（评审 B-M8：CLI 当前不存在 write-glob/shell 白名单装配面，留白会被实现成事实提权面）：发送端只做尺寸校验（随信封 64KB 总限）；接收端**存档不执行**——payload 原样保留供模型读取与审计，**不进任何策略装配**，明令禁止映射为 `--permission-policy` 参数或任何 allow 类标志（与决策 #1 否决「按消息声明」一致）。字段的真实消费面（与 CLI 策略求交执行）留 P3，届时另行立项。

### 5.4 inbound 策略存放与 fail-safe

- **desktop 在场**：per-session inbound 偏好存 renderer ui-prefs（desktop 既有持久化层，打开会话时同步）；v1 不动 CLI 会话记录契约（决策 #4 关联）。
- **desktop 不在场（CLI 自己排空）**：**两个消费者必须使用同一份有效 inbound 裁决（评审 R3-M07，P1 阻塞）**——原「CLI 读不到 ui-prefs → 按 config.json / §6.2 默认矩阵兜底」存在绕过面：目标 B 在 desktop 配置 `handoff=refuse`，消息到达时 B 正在 running（desktop 按 §8.2 第四步跳过，尚未执行 refuse 裁决）→ B 到达 stop 边界 → CLI 读不到 ui-prefs 按默认 allow 消费 → done。refuse 与 ask 属于**消息准入约束，必须跨消费点成立**。落地：desktop 持有用户偏好编辑权，将消费所需的限制同步至中立策略源（独立存放于 inbox 下，不涉及会话记录扩展），或向托管 run 提供具备更新语义的策略快照；**CLI 无法确认显式限制时不得放宽**（fail-safe：无法读取裁决源 = 按保守档，非默认档）。**人工 resume 仅豁免自动开轮门（wake 门），不豁免准入裁决**——desktop 自动唤醒 spawn 的也是 `run --session`，不天然代表真人 resume；一条已准入的 wake 消息可间接触发 CLI 排空其他尚未准入的消息，故 turn-start 与 stop 两处消费点执行**同一裁决规则**。
- **用户级总开关**：per-type 整体关闭，形态同 `channelWatchEnabled`（survey §1.3）：关 = 零副作用（不 watch、不扫、不投）。

### 5.5 im 类特殊纪律（已定，survey §4.10.3）

- 外部内容**永不可携带 `delivery: wake`**：投递裁决层强制降级为 `passive`（enforcement 在消费端，不信发送端自律）。
- 唤醒文案/注入文本**必须标注来源不可信**（`[untrusted source: im/{channel}]` 前缀，模板化）。
- im 类 inbound 默认 `ask`（§6.2）：人过目（Held）才可见可唤醒。

## 6. 投递语义

### 6.1 发送方 delivery × 接收方 inbound 矩阵（已定，survey §4.9.3）

fail-safe 落交集：

| 发送方 \ 接收方 | allow | ask（Held） | refuse |
|---|---|---|---|
| **wake** | 空闲自动开新轮（三态门内，§8.1） | 通知人批准后唤醒（`inbox_held`） | 不投递 → `failed(refused)` |
| **passive** | 只点亮未读（`inbox_received`） | 只点亮未读 | 不投递 → `failed(refused)` |

「不投递」的定义：信封转 `failed(refused)` 留审计，不进待批队列、不点亮。ask + passive 组合 = 点亮不请示（无唤醒意图就不打扰人）。

**ask 的具体样子（飞书 Held 卡，评审 R3-M09 重写，P1 阻塞）**：原描述存在四条规则叠加后**审批路径不可达**的矛盾——① IM 的 wake 强制降级为 passive（§5.5）；② IM 默认 inbound=ask（本表）；③ passive × ask 只点亮不产生 Held（§6.1 矩阵）；④ CLI 对 ask 只注入占位保留 pending（§7.3）→ 正常 IM 消息永远进不了「飞书批准条」，且 §6.1 的「批准后唤醒」与 §8.3 的「im 永不进 desktop spawn 路径」互相矛盾，消息滞留至积压上限。修订后的 v1 语义：IM 消息强制 passive；ask + passive 默认仅点亮未读，**人主动打开未读消息时可进入 Held 审批**（真实可达入口）；批准结果**绑定目标、消息 id 及内容**（同时绑定认领令牌——过期 UI 操作不得作用于新一轮认领，R3-M04 附带），授权后续合法排空读取，**不自动 spawn**；拒绝 → `failed(refused)` 留审计；「主动批准并唤醒」留待 IM wake 能力开放时定义。批准结果如何跨进程、跨重启生效（store 于 ui-prefs / 总线侧）随实现定，契约要求：幂等（同一批准重复提交不二次生效）、审计可见。

**两层 ask 措辞分离**（2026-12-11 元培确认准入语义时澄清）：**消息准入的 ask**（本节，inbound 三档之一）管「这条消息要不要放进来」，行为 = Held 待批；**run 运行中的审批/ask_user**（§8.3，防线第 4 道）管「放进来之后 run 干活时照常受审批管」。两者正交，互不替代；本文档「ask」单独出现时一律指前者。

### 6.2 按 type 默认值矩阵（已定，survey §4.10.4）

| type | delivery 默认 | inbound 默认 | 理由 |
|---|---|---|---|
| handoff | passive | allow | 会话间移交，人可见即可（哲学门保守侧） |
| followup | wake | allow（**矩阵豁免有前提**，决策 #10 + 评审 R3-M08：豁免**仅适用于经目标会话受信输入面确认的用户消息**——如 desktop run 存活时输入框入队（§8.5），普通发送工具不得声明 `from.kind="user"` 身份；直写盘声明 user 的信封不享恒 allow，按 session 来源常规裁决） | 消费点 = stop 边界（§8.4b） |
| subagent | wake | allow | 父授权传递，回父会话闭环 |
| scheduler | wake | allow | 用户预授权的定时触发 |
| im | passive | ask | 外部输入必须人过目 |
| 未知 type | passive | ask | 保守默认（§5.2） |

默认值只影响**未显式声明**的信封字段（delivery 缺省时按本表取值，评审 B-M3/M3）；同 `contextId` 续聊可放宽一档：`passive→wake` 升级仍记审计（`inbox_wake` 事件携带 contextId）。**「对端已确认过的协作链」操作化定义**（评审 B-N5）：该 contextId 下存在至少一条 `from.id` 等于当前目标 endpoint 且状态为 done 的信封（= 对端参与过本链并已被投递）；v1 不做更复杂的确认语义。**放宽的硬边界（评审 R3-M08，P1 阻塞）**：注册表同时规定各 type 允许的**来源组合与授权前提**——① followup 豁免仅适用于经受信输入面确认的用户消息（见上表）；② subagent、scheduler 的默认 wake 按对应凭证规则裁决（`subagent` 凭证 = 决策 #13 的父子关系校验、`scheduler` 凭证 = 用户预授权登记），**缺失凭证不得取得特权**——`from.kind` 是声明不是凭证（§5.2 同款原则），`subagent + session` 组合不得借 type 特权避开 #13 凭证校验；③ IM 强制降级（§5.5）及凭证校验失败产生的 delivery 上限**不可被续聊放宽规则再次升级为 wake**。

## 7. 双消费者协议（已定：协议两边中立）

### 7.1 两个消费者

**消费点分派原则**（评审 R1-M3/M2，元培 2026-12-11 视角）：`insighta run` 是无状态协议——每轮一个 spawn，进程生命周期 = 一轮。由此：**内核消费永远是机会主义的**，只存在于活 run 窗口内的两个挂载点（turn-start 首轮前，§8.4；stop 边界模型即将收束时，§8.4b）；**非 running 态的消费归 desktop**（唤醒 spawn，§8.2）。即消费点由「目标会话当前是否有活 run」决定，不由「哪个消费者在场」决定——desktop 与内核谁在场只决定谁**有机会**执行，running 态下内核排空严格优先（同进程续跑，少一次 spawn），两者竞争由 claim rename 裁决（§7.2）。desktop 不在 + run 不在 → 信封滞留 pending（不丢、不清、积压上限兜底，§3.4），等 desktop 上线或人 resume（机会主义闭环）。

| 消费者 | consumer 标识 | 职责 | 在场条件 |
|---|---|---|---|
| desktop 传话员 | `desktop` | watch + 扫描 + 三态门裁决 + 唤醒 spawn（§8.2） | desktop 进程运行中 |
| CLI 内核排空 | `cli` | 活 run 的两个机会主义挂载点：resume 首轮前扫**本会话**信箱（§8.4）+ stop 边界排空（§8.4b） | 任意 `insighta run --session` 存活期内 |

### 7.2 claim 竞态裁决

双方对同一条消息的竞争由 claim rename 独占性裁决（§4.2）：desktop 正要 spawn 时人恰好发消息触发 CLI resume 排空 → 谁先 rename 成功谁处置，落败方按 ENOENT 跳过该条。无锁、无协调进程——**但 claim 只裁决单条消息的处置权，不保证会话独占（评审 R3-M06，P0 阻塞）**：R3 时序（desktop 认领 M 准备唤醒 B → 用户同时 CLI resume B → CLI 没抢到 M 跳过 → CLI 继续执行用户任务 → desktop 也成功启动 B）→ **两个进程同时写同一份会话历史**，违反存储层并发前提（`JsonlMessageStore.cs`：「一会话一进程，不设轻量锁」）；`SessionManager` 的历史替换（先清空再逐条追加）在并发压缩下还会覆盖另一进程的新消息。desktop 进程内同样存在窗口（`bridge.ts` 检查 running 后需等待异步 spawn 才设置 running）。约束：**所有实际写入会话历史的进程须在加载历史前取得以 kernelId 为键的跨进程独占权，退出时释放**。**写权实现边界（R4-M02 修订）**：①「进程内内存态即可满足」**仅适用于 desktop 自身的 starting 视图**（保持 Execution 不落盘的既有决策），**不承担跨进程写权**——外部 chat 与 desktop 唤醒的 run 是不同进程，内存态互相不可见；跨进程写权必须使用 §3.7 统一互斥原语（kernelId 键）。② **写权获取时机必须早于首次历史读取**——实证锚点：`ChatSession.LoadAsync` 在会话创建时即读取历史（`ChatSession.cs:155-162`），写权不能延迟到 AgentLoop 才获取，否则加载-获取窗口内已有另一进程的历史视图，写回即覆盖。desktop 在首次异步启动操作前预留 starting 状态，统一协调人工输入、watch、空闲钩子及 Held 批准。③ **busy 是独立结果，不是投递失败（R4-M02 核心）**：目标会话写权被外部进程（常驻 chat、另一 run）持有时，desktop 唤醒路径的本批 claim **立即归还**（转回 pending/unread），**保留未读、不计失败重试次数、不计防环唤醒次数**——按投递失败处理会让合法消息两次后进 failed，立即回滚重扫会让 watcher 反复启动同一会话。④ **重新调度机制**：desktop 按 kernelId **合并自身回滚事件并限频重查**（退避重扫，不靠文件反复改名驱动）——写权释放后下一次重查重新裁决；**外部 chat 等待键盘输入期间不产生消费机会**（无 stop 判定点），其持有写权时的消息由重查兜底；chat 退出后即使无新文件事件，限频重查仍会最终重新裁决（S5b 验收点）。⑤ **M06 互斥只负责写权串行化，不是第三个接盘者（R4-M02/M08 分期澄清）**——「running 态排队等空闲钩子」的消费路径仍是 desktop 空闲钩子与 stop 边界，互斥本身不消费消息。

### 7.3 两边中立性论证（已定依据，survey §4.9）

- **CLI 无 desktop 在场时自己排空**：CLI 不做唤醒（不 spawn 别的会话——此刻它就是被 resume 的会话本身），只把本会话 pending 读走注入。人主动 resume = 人在场 = 豁免 **wake 自动开轮门**（无无人值守 spawn；仅豁免开轮门，准入裁决不豁免——R3-M07）；**但豁免不了 ask 的内容可见性门**（评审 B-M1：resume 的对象是会话不是信箱，im/未知 type 的正文在「人过目」前不得进模型上下文）——inbound=ask 的消息在 CLI 排空时只注入**无正文占位**：数量、受控 type 枚举、来源类别及**不透明消息标识**（R3-m09：真实文件路径仅供人工审批界面使用，不得进入模型上下文），信封留 pending 由 desktop Held 条或未来 CLI 命令处置（决策 #9）。delivery 区分在 CLI 侧坍缩为「未读报告」（allow 类 wake/passive 同形态注入，wake 的额外含义——自动开轮——只在 desktop 唤醒路径存在）。
- **desktop 无 CLI 唤醒语义时文件是唯一事实源**：desktop 的投递流水线只依赖目录协议（scan/claim/rename），不依赖 CLI 进程配合；CLI 退出、崩溃、从未启动都不影响信封持久性与 desktop 侧完整闭环（不变量 7）。
- **不双投**：注入路径（cli）与唤醒路径（desktop）对同一条消息由 claim 互斥；信封内容注入一次后即 done。租约固有残余窗口（持有者被回收后的双注入/双执行）见 §4.2——claim 互斥消灭「常规并发双投」，租期窗口是已知并文档化的例外，非绝对保证。

## 8. session endpoint 实现设计

### 8.1 三态生命周期门（已定，survey §4.11.1）

| 状态 | 定义（desktop 视角） | 投递语义 |
|---|---|---|
| **cold** | kernelId 有会话记录，**本 desktop 进程无显式激活记录**（R4-m04 修订表述：判据是激活记录而非「runs map 无映射」——已有句柄映射、真人未激活、无运行进程的预注册会话按旧表会落在三态之外；T10 验收须断言分类结果确为 cold） | 只被动可见（列表未读标记），**不自动唤醒** |
| **mounted** | **显式用户激活记录**（评审 R3-M10，P2-① 阻塞：仅真人主动打开会话或主动提交任务可授予；列表枚举、LAN 预注册、启动恢复、反向索引建立及自动唤醒均**不授予**——原「runs map 有映射」判据失效，见下方门说明），当前无 run | 可自动唤醒（delivery×inbound 门控，且须同时满足 #8 per-session 开关） |
| **running** | 有活 run 进程 | 排队，文件留 pending；消费优先序 = 内核 stop 边界（§8.4b）> desktop 空闲钩子（§8.2） |

- **cold→mounted 必须设门**（本节最重要安全阀）：desktop 重启后激活记录清空 = 全部 cold；若「idle 即唤醒」，启动扫描会把所有带 pending 的会话挨个 spawn（「重启 = 全库自动接力」，哲学门失守）。mounted 资格只由「人在本进程打开过该会话」授予。**判据实现警示（评审 R3-M10，P2-① 阻塞）**：`runs map` 有映射 ≠ 真人打开过——desktop 的 `listAllSessions()` 遍历历史会话并为无映射者批量 `registerHandle()`（`aware-backend.ts:220-238`），而加载项目列表（`projects.ts:123-128`）即调用它：重启后单纯加载列表就会让全部历史会话进入 runs map，已开自动接力的会话被误判 mounted，冷启动安全门整体失效。因此 **mounted 资格由本进程内独立维护的显式用户激活记录决定**（与 runs map、反向索引分离的内存态），验收含专项：**重启 → 加载完整项目列表 → 不打开任何会话 → 零自动 spawn（R3-T10）**。**【建议，待拍板】**：提供 per-session 开关（默认关），存 ui-prefs（决策 #8）。
- **running 与 awaiting-input 区分**（已定，survey §4.2）：卡在权限/ask 的 run 必须与 running 区分——唤醒消息应排队而非 spawn；判据 = bridge `pendingPermissions`/`pendingAsks`（`bridge.ts:81-87`）中**该会话的** pending 非空（评审 B-N3：两表是 requestId 键控的全局表，须按 `pending.run` 所属会话过滤，不得按表级空判）。同理，runs map 以 handle 为键（`bridge.ts:78`），kernelId 三态推导需经 §8.5 的反向索引匹配。
- **运行态不落盘**（已定；R4-m04 判据次序修正）：**三态推导次序 = 先判本进程 starting / running / awaiting-input（bridge 内存态），其余会话按显式激活记录分 mounted / cold**——句柄映射（runs map）**只用于寻址**（kernelId→handle 反查），不参与三态裁决；desktop 重启后激活记录清空 = 全部 cold，构造上正确（survey §4.2）。mounted 会话的自动启动仍须同时满足 #8 per-session 开关、§6.1 有效裁决与 §8.7 防环限制（三者是并列前提，非替代关系）。

### 8.2 desktop 投递流水线（survey §4.11.3 展开）

```
InboxWatcher（复用 ChannelWatcher，root=~/.insighta/inbox，3s 防抖，watch 失败降级轮询）
  事件 → 触发全根扫描（watch 事件会丢，扫描才是事实核对）
scanAll():
  遍历 {endpoint}/{type}/ 两层 → 逐条 {id}.json：
    ┌─ 1. 解析信封：毒丸 → 单步 rename(pending → dead)，不 claim（§4.6：id 从文件名取）
    ├─ 2. 会话记录存在性：kernelId 无记录 → 单步 failed(target_absent)（评审 B-N2）
    ├─ 3. to.endpoint 与目录段比对：不一致 → 单步 failed(target_mismatch)
    ├─ 4. 三态门（§8.1）：cold → 仅点亮 badge（inbox_received，不展示内容），跳过；
    │     running / awaiting-input → 跳过（等空闲钩子/stop 边界）
    ├─ 5. 准入裁决（§6.1）产出**唯一有效动作**（R4-M08）：refused（**不点亮不展示**，单步
    │     failed(refused)）/ unread（点亮留 pending）/ held（ask+wake → claim 独占待批态，
    │     评审 B-M6：防 CLI 排空抢注；超租期自动回 pending 重新裁决）/ allow-wake。
    │     **原始 delivery 字段不参与任何分支判断**——凭证校验降级为 passive 的消息不因
    │     原始 wake 意图启动（walkthrough 曾犯此错，R4-M08 指正）
    ├─ 6. 仅对 allow-wake 集合 claim（consumer=desktop）
    ├─ 7. kernelId→handle 反查（§8.5）→ 组装 task → spawn resume（§8.3）
    │     spawn 失败 → 立即回滚 pending（附 _attempts，§4.3；_attempts ≥ 2 转 failed）
    └─ 8. **输入持久化成功 → done**（R3-M05 确认点，§4.2；run.started 观测仅 in-flight
          视图态；批原子 W3）。**AppendMessage 失败 ≠ 未接收（R4-M06）**：确证未接收才
          整批回 pending（禁止半批 done）；结果未知（异常/超时/索引更新失败）→ 保持
          claim 转待对账，恢复时按批次接收记录对账（§4.2 ⑤）

空闲钩子（run 退出 then，`bridge.ts:508-530` wireRun 内 waitForExit().then）：
  只扫该会话 pending → **重走 §6.1 裁决**（R4-M08：到达/重扫/审批/延迟重试复用同一裁决，
  只启动最终获准唤醒的集合）→ 批量排空：一次 run 携带 n 条摘要（合并投递，逐条 claim、逐条 done）
  **扫空即不 spawn**（§8.4b 优先序契约：stop 边界已消费的消息对 desktop 不可见）；
  **pending 非空 ≠ 可启动集合非空（R4-M08 S4）**——集合全为 passive/unread 时只点亮，
  不为 passive 单独触发新回合（「在已有回合内读取」与「触发新回合」是两个动作）

desktop 启动 → 全量扫描 → 只做未读点亮，不 spawn（cold 门）
inbox_held 批准 → **重走 §6.1 裁决（R4-M08：批准 ≠ 自动启动）**——最终获准唤醒的集合非空
  才 claim→spawn；集合为空（如已被降级 passive）只补 done/unread 投影，不 spawn
inbox_held 拒绝 → 单步 rename(claim → failed(refused))
```

### 8.3 唤醒 run 组装（survey §4.11.4，已定语义）

- `insighta run --session <kernelId> --task-file` 直接 resume——**绕过 desktop 句柄**。
- `--permission-policy` 沿用会话存档档位（bridge permissionModes，`bridge.ts:92`）；**im 类强制 default**——外部输入不允许 full-access 无人值守（决策 #1 的具体化建议）。
- model/thinking 不带，走 CLI 解析链回落会话 override（与 registerHandle 既有语义一致，`bridge.ts:259-278`）。
- 无人值守 run 的 ask_user/权限请求照常浮 UI，**不静默自动批准**（survey §4.5）。
- task 文案 = **统一逐消息投影契约（评审 R3-M12，P2-① 阻塞）**：desktop 唤醒与 CLI 注入采用同一契约，每条保留**消息 id、contextId、来源与可用回信地址**（#3 回信机制与 §8.7 防环都依赖这些信息抵达实际使用者），按 type 携带完成任务所需的正文或可解析指针（带 description；来源标注 §5.5）；多条堆积合并投递时**必须保留消息边界**（R3-T14：两个来源的 handoff 合并投递，回信分别保留正确来源/replyTo/contextId）。自动唤醒携带宿主确认的运行来源，以系统注入语义进入历史；**防环计数仅由实际真人输入重置**——`Agent.cs` 会把普通 `--task-file` 内容构造成用户输入并触发 `AgentUserPromptEvent`，desktop event-mapper 也会把它渲染成用户消息（含 agentTurnStart 兼容回退从 Input 合成用户消息的路径），若防环以该事件为真人介入信号，每次自动唤醒都会重置计数——真人信号必须排除自动唤醒产生的输入。
- payload 权限字段（§5.3）v1 **只随信封存档**（模型可读 + 审计），不进策略装配、不映射 spawn 参数（§5.3 v1 处置，评审 B-M8）。
- 「im 类强制 default」当前不可达（im 永不进 desktop spawn 路径，§5.5 已强制降级）——保留作**未来放开 im wake（Held 批准后）的前置约束**，评审 B-N4。

### 8.4 CLI turn 边界排空（survey §4.8/§4.11.2）

- 时机：`insighta run --session <kernelId>` 的 AgentLoop 首轮前，扫 `~/.insighta/inbox/{kernelId}/**` 的 pending。
- 形态：**新增注入而非伪装用户消息**（survey §4.8）——复用 StopDecision 同族的 `Source=SystemInjection` 机制：user role + `<system-reminder>` 包装，落盘保留、LLM 投影按既有规则消费；desktop 回放过滤已落地（desktop 仓 `9845249`），零新增契约。
- 注入内容 = 每条一个摘要块：summary + body（若有）+ refs 清单；标注「未读消息」语义，模型自行用 read_file 打开 refs。**inbound=ask（im / 未知 type）例外**（评审 B-M1 / 决策 #9；R3-m09 收紧占位内容）：模型侧占位仅提供**数量、受控 type 枚举、来源类别及不透明消息标识**——真实文件路径仅供人工审批界面使用，未批准正文不得经总线投影或 refs 自动展开进入上下文（运行于同一账户下模型具备任意文件读能力，路径本身构成提示词旁路，隔离边界 = 未经裁决的内容不以任何形式抵达模型）；信封留 pending。
- 排空动作：逐条 claim（consumer=`cli`）→ SystemInjection 实际追加并持久化成功后逐条 done（R3-M05 确认点，§4.2；组装完成仅表示投递进行中）。注入前 run 崩溃 → claim 超租期自动回收。
- CLI 排空**不做**跨会话扫描：只处理当前 resume 会话自己的信箱（§7.3 中立性）。

### 8.4b stop 边界机会主义排空（评审 R1-M1，元培 2026-12-11 视角：follow-up 的消费点）

**动机**：agent 还在跑时用户追加后续任务（follow-up / steer 类），不应走「run 退出 → desktop 重新 spawn」两段式。模型即将收束（stop 判定点）是内核内的天然消费点：查信箱有 pending → 注入继续跑，同进程续跑保住工具结果/工作集/记忆快照，且**不改 run 协议**（完全落在既有 AgentLoop round 循环内，`AgentLoop.cs:305-315` 拒绝即 continue）。

**挂载点（代码已预留，但消费提交不能发生在策略评估内——评审 R3-M11，P2-② 阻塞）**：`IStopDecisionPolicy` 是「模型想停时询问策略，策略自己读自己的状态源」（`StopDecisionModels.cs`）——新增 `InboxStopPolicy : IStopDecisionPolicy` 读 `~/.insighta/inbox/{kernelId}/` pending，与 `TodoStopPolicy` 同构；`StopDecisionPipeline.InjectionMode.History` 的 XML 注释已写明「未来 inbox 消息 / steer」。**但实际管线调用顺序（代码实证）与「评估内完成消费」的朴素做法冲突**：`StopDecisionPipeline` 先调用全部策略 `EvaluateAsync`（L111-138）→ 再判断 Hard/Soft 预算是否放行（L149-176）→ 合并反馈生成注入消息（L178-187）→ `AgentLoop` 最后实际追加历史（L308-315）。若 `InboxStopPolicy.EvaluateAsync()` 内完成 claim、组装、done，随后管线因轻推预算用尽而放行（StoppedAfterNudge / StopCheckGaveUp），**消息就被静默消费**。契约：**InboxStopPolicy 在评估阶段仅生成候选**，并应用预算过滤去除不能完整容纳的消息；**通过过滤的候选在注入之前先完成认领（取得处置权）并复核准入，仅用成功认领的成员重建注入投影（R4-M03：认领先于写入历史——desktop 抢先 claim 后 chat 不得再写该消息）**；由 AgentLoop **唯一追加一次**注入文本，**持久化成功后逐条确认（done）并继续下一轮——「继续」是注入后的模型调用，不是 Allow 放行**（`AgentLoop.cs:308-315` 的 Allow 语义 = 允许停止；伪代码曾把 done 后 `return Allow()` 写成收尾，followup 没有获得继续执行的机会，R4-M03 指正）；**没有可执行候选时才按其余策略决定是否停止**；确认结果不明转对账（§4.2 ⑤），不立即重投；**未入选、被截断、预算耗尽或最终放行的消息不得完成消费**——stop 管线需要补「准备（评估）→ 认领（处置权）→ 确认（消费提交）→ 放弃（回滚）」四阶段契约，建议在 P0 就保留该接口形状（Store 抽象依赖它）。

**边界条件（机会主义消费的真实下界，防验收误解）**：

- **轻推预算管线级共享**（评审 R1-m4，代码实证；R3-M11 补强；R4-M03 判据修正）：Soft 放行判据 `_nudgeCount >= 1` 是管线级计数不分策略——todo 先触发过轻推后，followup 在同一 stop 边界**不会被消费**（再次停即放行 StoppedAfterNudge），落回 desktop 空闲钩子路径（这是**现状代码实证**，非设计目标）。合并反馈共享 `MaxFeedbackLength=700` 截断——且该截断发生在 `Normalize()` **逐策略**阶段（先逐策略截断、后合并），Inbox 单策略内部仍可能截掉部分信封；「合并共享上限」的旧表述与实码不符。验收断言不得按「每次 stop 都会排空」写。**目标语义（R4-M03）：Inbox 与 Todo 是独立证据、独立预算、互不短路**——Todo 已轻推、Inbox 未用时，Inbox 仍应可消费一次；Inbox 预算耗尽时 Inbox **退出自身裁决**，不得改变 Todo Hard 拒绝的原判（一方预算耗尽不豁免另一方的职责）；实现上要求 `InboxStopPolicy` 使用独立 Soft 上限（管线级计数改造为按策略分账，P2-② 范围）。**截断后的确认不保证 T09（R4-M03 补充）**——文本截断后再确认也不能保证消息完整抵达，未入选消息的半段文本同样不得进模型上下文：预算过滤发生在认领之前，被过滤的消息不留任何已写投影。
- **越界放行**（评审 R1-N1）：`round >= maxToolRounds` 时管线直接 Allow——最后一轮的 stop 边界排空不发生；awaiting-input（权限挂起中）无 stop 判定点，挂起解除后的下一个判定点恢复。
- **装配门**【建议，待拍板】（评审 R1-m5 / 决策 #11；R3-M11 修正判据；**2026-12-14 方案 A 定稿，决策 #14**）：现有整条管线被 `ShouldAssembleStopCheck`（`AgentFactory.cs:342-350`）门控，首条件 `enableStopCheck` 默认 false——followup 投递是总线语义，不该依赖 stop-check 实验开关；建议 per-policy 装配面（`StopDecisionOptions.Policies` 按各自宿主开关组装）。**`agentConfigOverride is null` 不可用作装配判据**——其真实匹配集合是 {chat 主代理, run 主代理} 而非「非子代理」，单独使用会让 chat 也装配 InboxStopPolicy。**装配判据按方案 A 采用正向白名单，按信任轴分档**：① **无人值守 run 宿主：默认装配**（desktop 唤醒与 CLI 排空两消费点共享 run 通道，§8.3 统一投影契约）；② **chat：per-session 开关默认关**（决策 #14 / §1.3——常驻等外部事件的会话显式开启，人在场是最佳消费条件；普通对话默认安静避免注意力污染）；③ **内部子代理：形态性排除**——当前 delegate 同步执行、无 stop 边界消费场景，但技术上无障碍（同内核/同存储/同权限链），**P2-② subagent 后台化落地时作为明确扩展点纳入装配判据**（不再以「结构性排除/死代码无害」表述——死代码在信箱意外非空时会产生超出设计的消费行为）；④ **外部子代理：结构性排除**（决策 #12 单向模型，不可控输入不设消费回环）。判据落地沿用**通道差异归通道所有者**原则（2026-11-27 AgentFactory 通道无关化先例），**按本次调用的宿主身份与执行角色分别装配两个消费点（R4-M01，不按宿主类推断）**：普通主 run（RunApplication，desktop 唤醒与直接 CLI）默认装配 stop 消费、**其 resume 才执行 turn-start 读取**（首轮 run 取得 kernelId 后也可能收到 followup）；**`run --profile` 默认不装配两个消费点**——profile 具备静态预授权但属受限调用，不得把目标会话的其他未读任务带入本次执行；ChatApplication 按 #14 per-session 开关装配（R4-m01：与 #8 开关分立、按 kernelId 分开保存）；AgentFactory 仅提供 Policies 注入点（TODO #50 `IsInteractiveSession` 移除的依赖前置），**内部委派从父模板构造时显式清除 Inbox 策略、开关与已绑定收件地址**——宿主模板复制（`with` 表达式）不得把父会话的 Inbox 能力带给子代理（与 ApplyProfile 漏属性同类陷阱：缺的是属性传递，测试全绿也发现不了，须专测）。验收含专项：**profile 与内部子代理的信箱存在合法消息时，两个消费点均不得误读或认领（正例）；仅以「子信箱为空」做负例无效**。并使用**独立的 Soft 档**——现有 Mode 是整条管线共享的（非交互 FullAccess run 已被装配为 Hard，`AgentFactory.cs:358-364`），无法直接兑现 Inbox 固定 Soft；机会主义消费者不该有 block 预算。

**排空动作**：与 §8.4 同构，**顺序即契约（R4-M03）**——评估仅生成候选（R3-M11）→ 预算过滤去除不能完整容纳的消息 → **逐条 claim 取得处置权（认领先于任何历史写入）** → 复核准入 → 合并摘要注入（Reject 反馈，仅含成功认领成员）→ SystemInjection 由 AgentLoop **唯一追加**并持久化成功后逐条确认 done（§4.2 R3-M05 确认点，非「组装完成」）→ **管线放行继续下一轮**；未入选/被截断/预算耗尽/最终放行的消息不得完成消费（回滚 pending，不消耗重试计数）；确认不明转对账（§4.2 ⑤），不立即重投。followup 类**豁免 inbound 门**（决策 #10，前提见 §6.2 矩阵行 R3-M08 修订），其余 type 沿用 §7.3 的 ask 占位规则。

**与 desktop 空闲钩子的优先序**（评审 R1-m1，写为契约）：run 存活期内 desktop 三态门本就跳过 running（§8.2 step 4）→ stop 边界在进程内 claim → run 续跑不退出 → 最终退出时空闲钩子扫到空信箱，**扫空即不 spawn**（空闲钩子必须实现该短路）。stop 边界已消费的消息对 desktop 不可见。残余竞争窗口仅「run 退出瞬间 vs 一次 stop 判定 claim 在途」，由 claim rename + ENOENT 落败覆盖（§7.2）。

### 8.5 desktop 侧实现缺口清单（survey §4.11.5，行号 2026-12-10 核实）

| 缺口 | 现状证据 | 改动 |
|---|---|---|
| `promptKernel(kernelId, task)` 入口 | bridge 现只有 `prompt(handle, ...)`（`bridge.ts:130`），以句柄为键 | 新增按 kernelId 直达的 resume 入口（含「从未打开过的会话」） |
| kernelId→handle 反查 | 现只有正向 `kernelSessionId(handle)`（`bridge.ts:195`）；反向 `isKernelSessionActive` 靠遍历（`bridge.ts:205-210`） | 新增 `Map<kernelId, handle>` 反向索引，`registerHandle` / `wireRun started` 双写点维护 |
| inbox watcher 挂载 | ChannelWatcher 已通用化（`watcher.ts:27-34`，root 可配） | 实例化 root=`~/.insighta/inbox`，生命周期随 bridge；**复用仅限框架层，扫描器重写**（R3-m07：新 Inbox 扫描器识别 endpoint/type/file 三层，`scanSnapshot()` 固定两层遍历不适用） |
| 消费状态机落盘 | 无（全新） | §4 状态机 desktop 侧实现（scan/claim/done/failed） |
| 三态门推导 | running（`bridge.ts:64`）/ pendingPermissions / pendingAsks 均已有 | 组装为 `classifyKernelSession(kernelId)` 纯函数 |
| 空闲钩子接线 | run 退出 then 已有（`bridge.ts:508-530`） | 追加「扫该会话 pending」动作 |
| UI 事件 | eventEmitter 管道现成（`bridge.ts:94`） | 新增四枚事件（§8.6） |
| followup 发送面（决策 #10） | 无（run 存活时 desktop 输入框的入队动作不存在） | 新增：run 存活时输入框 → 写本会话 `followup/` 信箱（`from.kind="user"`），over_limit 时发送端预检拦截并给出可见提示（评审 R1-N2） |

### 8.6 UI 事件面（走现有 bridge eventEmitter，survey §4.11.5）

- `inbox_received`：未读点亮（会话列表徽标；cold/running/passive 都可能触发）
- `inbox_wake`：自动接力发生（附消息摘要 + contextId，审计可见；passive→wake 放宽升级也走它）
- `inbox_held`：ask 准入待批（批准条；消息已处于 claim 独占态，评审 B-M6——批准 → 重评 wake 投递；拒绝 → `failed(refused)`；超租期回 pending 重新裁决，天然获得崩溃恢复）
- `inbox_paused`：防环暂停（§8.7 乒乓上限 / 速率上限触发；人工恢复），评审 B-N1

### 8.7 防环（survey §3 不变量 4）

LoopGuard 资产内核无关可直用（`guard.ts:44`，survey §1.3），但总线场景四层收窄为**一层 + 两限**：

- **乒乓上限**（保留）：计数键从 topic 换成 **contextId**（防环按链计数；R4-m03 修订计数口径——**按成功启动的 run 对每条关联链至多记一次**：一次 run 携带 n 条同链消息只 +1；busy、未读点亮、拒绝、spawn 失败、held 待批**均不计**）；10 分钟窗口 ≥6 次唤醒且无真人介入 → 暂停该链投递（`inbox_paused` UI 事件，人工恢复）。真人介入信号 = `noteUserMessage()` 同款钩子。**回执不再自动生成回执（R4-m03）**：完成通知是对原任务的**一次性**终结消息，其本身不触发自动回执/自动唤醒——A→B→A 的「互答」只在确有新任务时发生（续聊消息须显式表达新任务请求）；终结回执到达后该链计数即止，无新任务则返回一次即止。**计数清理的作用域**：真人介入清空该链计数（contextId 维度）；人工恢复 `inbox_paused` 清空的是**被暂停维度的计数**（链或 endpoint），两者作用域独立、不互相波及。
- **per-endpoint 唤醒速率上限**（评审 B-M7 新增，【建议，待拍板】10 分钟 ≥6 次）：按**目标 endpoint** 全局计数（不分链；R4-m03 口径——仅**成功启动的 run** 计数，每 run 至多 +1，失败/拒绝/待批不计）——防「每次新 contextId 绕过链级乒乓上限」；触发 → 暂停该 endpoint 的自动唤醒（passive 点亮不受影响），`inbox_paused`，人工恢复。
- **自投递拒绝**（评审 B-M7 新增）：`from.kind == "session" && from.id == to.endpoint` → `failed(refused)`——备忘录无投递价值，且堵住 A→A 新链自激。
- **尺寸上限**（保留为发送端静态限制，§3.4）：单条即拒。
- **积压上限**（已拍板，2026-12-16 Phase 1 实现采纳 + 元培追认 R-1，32 条）：突发限流（Claude 同款，survey §2.1）；注意它约束的是队列长度不是 spawn 速率——唤醒 run 会即时排空信箱，真正的速率兜底是上面两道上限 + 决策 #2 发前确认 + #8 mounted 门。
- **自写抑制 / hash 去重**（裁撤）：信封非会话自写文件；幂等键 id 已取代内容 hash。**残余**（评审 B-M7 注明）：发送端丢状态后重新生成 id 重发同内容，id 幂等不拦——靠速率上限 + 人审兜底。

## 9. GC 与生命周期（survey §4.10.5）

- **done**：保留 7 天后清理（**【建议，待拍板】**默认值）。**起算点 = 实际状态转换时间（评审 R3-m06）**：消费者改写 done 时在信封追加 `_doneAt` 注记（UTC wall clock），GC 优先读取；缺注记时回退文件 mtime（done 文件名 `{id}.json` 无内嵌 ts，不同于 claim）。
- **failed/dead**：保留至人工处置；超期（**【建议，待拍板】**默认 30 天，评审 C-Minor2）归档不删除（移入 `~/.insighta/inbox/_archive/`，退出活跃扫描视野——扫描器忽略 `_` 前缀族）。**归档原子性与内部布局（评审 R3-m08）**：归档目标先落**临时词法命名空间**（`_archive/` 下 tmp 名），逐文件 rename 至最终归档名；`_archive/` 内部按 `endpoint/type/` 镜像原路径，同名冲突（原文件重发后再次终态）加 `{ts}` 后缀去重；**GC 删除只允许作用于「已归档副本」或「未进入归档流程」的文件**，归档中间态（tmp 已建、最终名未落）的文件不得删除——避免归档竞争导致文件永久丢失。`_` 前缀目录不参与 active 扫描与状态族枚举，与 watcher 忽略 `.` 开头条目同纪律）。
- **孤儿信封**：endpoint 目录无对应会话记录且全部信封为终态 → 归档。**归档粒度 = 逐文件，整目录归档否决（R4-M09 修订）**——R3-m08 反例成立：发送方预检通过后暂停 → 目标删除完成且 GC 扫空判全终态 → 发送方恢复并发布新 id → **整目录归档会带走这条迟到发布的 pending**；归档 tmp 保护只覆盖副本写入，不覆盖目录成员变化。修订纪律：GC **逐文件**在互斥保护（§3.7 原语，目录级或逐 id）内**复核原件仍为终态**后归档；全部成员归档完成后仅**尝试非递归删除空目录**（目录非空 = 有新成员，保留并退出本轮）；有 pending/claim 的 endpoint 不清理（订阅豁免同族，survey §1.3 session-gc 先例）。**孤儿判定前置形状门**（评审 R2-F5）：仅对 `^[0-9a-f]{12}$` 形状的目录做 session 孤儿判定——非 kernelId 形状目录（未来 role/binding endpoint、`_archive/`）不在 session 扫描语义内，顺带为 P2-⑤ 预留干净命名空间分界；子会话目录（记录存在但不可达，§1.3 父→子非目标）永不归档，终态文件留存审计。
- **会话删除/归档联动**（§2.3 死亡的执行面；评审 C-Minor1；R4-M09 协调修订）：**删除**——desktop session-ops deleteInsightaSession 与 CLI `insighta sessions delete` 各自追加一步：该 kernelId 目录下 pending/claim → `failed(target_deleted)`（consumer 标记实际执行方），协议两边中立。**删除与发布的协调（R4-M09）**：① 发送方在**发布临界区内**（互斥保护已持有，§3.7）**复核目标仍可寻址**——预检通过后暂停、删除在临界区等待期完成的交错，由临界区内的复核拦截（结果 = 明确拒发 `target_deleted` 或可核查失败）；② 删除的清扫动作与发布共享同一目标协调项——引入**目标级短锁**（目标 endpoint 维度，与会话长写权分开：运行中的会话不得因收信清扫被长时间阻塞）；③ **语义分离**：`target_deleted` = 明确命中删除联动（清扫动作实际执行）；`target_absent` = 仅观测到目标不存在（§8.2 步2 的被动观测路径）——两个码不得混用（walkthrough S6 曾把步2 写成 target_deleted，R4-M09 指正）。**归档**——survey §4.10.5 的第二子句，依赖决策 #4 的 lifecycle=archived 落地：archived 会话的 pending 信封处置（转 `failed(target_archived)` 或保持 pending 仅停唤醒）随 #4 拍板时一并定，v1 不实现。
- **claim 清扫**：GC 顺带回收超租期 claim（等价 §4.2 租期回收路径，防 claim 文件永久滞留）。**前置检查**（评审 M4）：同 id 终态文件（done/failed/dead）已存在时只删 claim、不回收 pending——防「已终态消息经孤儿 claim 死而复生」。
- **tmp 清扫**（评审 m7）：跨进程崩溃/磁盘满残留的 `{id}.json.tmp-{writer}-{ts}` 超过 **【建议，待拍板】1 天** → 删除（进程内 finally 清理覆盖不了跨进程崩溃）。
- **生命周期钩子**：GC 只动终态文件、超龄 tmp 与空目录，永不触碰 pending 与未到期 claim（§4.1 唯一入队形态的完整性保障）。**GC 触发频率**【建议，待拍板】每小时一次（desktop 全量扫描时顺带执行）。
- **订阅豁免回接**（评审 C-Nit3）：「有活跃订阅的 endpoint 不清理」的豁免语义属 P3（订阅概念 P2-⑤ role endpoint / P3 才引入），届时重审本节豁免规则并补充订阅登记形态。
- **【建议，待拍板】执行者**：desktop 传话员顺带执行（全量扫描时低频触发，如每小时一次）+ CLI 内核命令 `insighta inbox gc` 兜底（desktop 长期不在场时终态文件累积由兜底命令解决）。P2 实装前者、立后者契约。

## 10. 分期与验收标准（survey §4.10.6 底座视角重排）

### P0 底座契约（立项前定死）

范围：Endpoint 抽象与身份生命周期（§2.3 出生/死亡/占位）、目录路径收敛（§3.1，survey §4.8 的 `sessions/{父}/inbox/` 形态废弃、不实现）、消费状态机（§4）、权限交集原则（§5.2/§5.3）、Message/WorkItem/Execution 三分边界（§1.3）。

验收标准：
- 状态机单元测试覆盖全部迁移路径，含 Windows 语义专项：同目录 rename 原子性、**目标存在语义按运行时分叉（§3.2：.NET IOException vs Node 静默替换——Node 侧排他协调用独立协调名，断言零字节 pending 从未可见，R3-T01）**、短时锁重试、claim 竞态（N 消费者并发认领恰一生效）。
- 租期回收测试：模拟消费者崩溃（claim 不释放），租期过期后任一消费者可回收；回收后原持有者完成动作落败不误投；**回收与同名终态并存时只删 claim 不复活（评审 M4）**。
- 回滚上限测试：spawn 连续失败两次 → failed(spawn_failed)，不存在无限回滚循环（评审 M3）。
- 信封校验测试：毒丸样例集（必填缺失/高 version/超限/枚举非法）全部落 dead(schema_invalid)，不 crash。
- 幂等测试：同 id 重复发送——含原消息处于 pending / claim / done / failed / dead 五种状态的复查场景——全状态族预检命中即跳过，不产生第二条（评审 M1）。**并发交错反例（R3-M02）：两个写方并发重发同一 id、第三方在两次发布之间将其 claim——断言任意时刻至多一份可消费实例（R3-T02）；现有五状态顺序测试无法覆盖该反例。**

### P1 通用协议

范围：信封 v1 终稿（§3.3 全字段含 to/payloadType/payloadVersion）、按 type 默认矩阵（§6.2）、ack/reply/complete 语义定义（文件总线阶段动词 = 文件操作：**ack = claim，reply = 写回信信封，complete = done**；API 签名是 CLI 内核契约的事，不在本文展开，survey §4.10.6）、重试/死信/清理/审计策略（§4/§9）。

验收标准：
- 信封 schema 双向测试：合法样例（§3.6 两个示例）通过校验；字段表（§3.4）逐行有对应断言。
- 默认矩阵测试：**验收使用注册表驱动**，而非硬编码列表（R3-N05）——当前注册表五种 type（handoff、followup、subagent、scheduler、im）× 两 delivery 意图组合裁决与矩阵一致；未知 type 落保守默认；**新增 type 只改注册表即通过全部矩阵用例**（防硬编码 type 清单腐化）。
- im 纪律测试：wake 强制降级、来源不可信标注存在、inbound=ask 生效。

### P2 场景接入（从 session 起步）

Windows 首个被动 handoff 切片的入口、回执与范围见 [Windows 被动 handoff](inbox-handoff-phase1.md)。

范围：① session-to-session handoff（survey §4.1 传话员 + 本文 §8 全节，desktop 缺口清单 §8.5 全部落地）；② subagent 后台化完成通知（survey §4.8 改走总线，type=subagent）+ **stop 边界机会主义排空**（§8.4b，`InboxStopPolicy`，follow-up 场景的消费点，依赖决策 #10/#11 拍板 type 与装配门）；③ im gateway（Held 门 + 来源不可信标注）；④ scheduler；⑤ agent teams 通信（role endpoint + 逻辑寻址钩子）。

验收标准：
- **handoff 端到端**：A 发 handoff → desktop 投递 → B 冷/挂载/运行三态行为各符合 §8.1 → B 完成 → 回信沿 contextId 回 A。实弹三态各一轮（含 cold 只点亮不 spawn 的负断言）。
- **subagent 通知端到端**：后台子代理完成 → 信封落父会话信箱 → 父会话 turn 边界排空注入（或 desktop 唤醒 wake 路径）→ done；`sessions/{父}/inbox/` 旧形态零残留（§3.1 收敛断言）。
- **防环实弹**：构造自激链（A↔B 互发同 contextId），乒乓上限触发后链暂停、真人介入信号解除。
- **CLI 排空实弹**：无 desktop 进程在场，直接 `insighta run --session` resume，注入出现在首轮上下文且 desktop 回放过滤正常（复用 SystemInjection 既有断言）。
- **stop 边界实弹**（评审 R1-M1 配套，依赖决策 #10/#11）：活 run 存活期内投递 followup 类信封 → 模型宣布完成时 stop 边界消费 → run 续跑不退出 → 完成后退出，desktop 空闲钩子扫空不 spawn（§8.4b 优先序断言）；连带验证轻推预算共享边界（todo 先触发过轻推时 followup 落回空闲钩子路径，§8.4b 边界条件）。

### P3 基础设施演进

多 Store 实现（文件 → SQLite/远端，接口先行抽象 scan/claim/transition 三原语）、多 Delivery Runtime、endpoint 动态发现、跨机器（survey §7 Hermes #132061 线索）、订阅/路由/过滤完善（订阅豁免回接见 §9）。

P3 前置验收（评审 C-Nit2 具体化）：① 架构检视——scan/claim/transition 三原语收敛为单一模块，投递流水线（§8.2）零改动可指向新 Store；② Store 冒烟替换测试——以内存 Store 实现三原语跑通 P0 状态机测试全组，行为等价。本节为演进期判据，弱于 P0-P2 的逐条测试程序（评审已认可可接受）。

> survey §4.10.6 的「明确不做」四条（Execution 落盘 / 按信封路由 / 死信自动重放 / agent 间加密）全程有效，见 §1.3（评审 C-Nit1）。

### R3 评审补充验收用例（故障注入矩阵，`inbox-message-bus-review-r3.md`）

上述 P0-P2 验收为正向路径；以下 14 项为 **R3 交叉评审（ChatGPT/Astra）给出的故障注入与竞态反例**，多数直接对应本文 Major 修订（T 编号 ↔ R3-M/m 编号），施工时与正向用例同级验收：

| # | 场景（故障注入） | 预期 |
|---|---|---|
| T01 | Node 发布过程中消费者持续扫描 | 零字节 pending 从未可见（R3-M01/§3.7 发布互斥协议） |
| T02 | 同 id 双写方并发，期间第三方 claim | 始终至多一份可消费实例（R3-M02/§3.7 幂等互斥） |
| T03 | 旧消费者写好回滚 tmp 后暂停，待他人回收再恢复 | 不重建旧 claim（R3-M04/§4.3 失效持有者禁令） |
| T04 | Held 卡过期后重新认领，再点击旧批准按钮 | 旧审批无效（R3-M04 附带/§6.1 Held 绑定认领令牌） |
| T05 | `run.started` 后、本轮输入落盘前杀进程 | 不产生无接收记录的 done（R3-M05/§4.2 确认点） |
| T06 | 人工 CLI resume 与 Desktop 自动唤醒同时发生 | 同一会话至多一个历史写入进程（R3-M06/§7.2 会话独占） |
| T07 | Desktop 配置 refuse，目标正在运行 | turn-start、stop 均不注入正文（R3-M07/§5.4 同一裁决） |
| T08 | Todo 已用完轻推预算，再收到 followup | followup 保持可投递（R3-M11/独立 Soft 档） |
| T09 | 多条 followup 合并超过反馈长度 | 未完整入选的信封不被确认（R3-M11/三阶段契约） |
| T10 | Desktop 重启，仅加载项目列表 | 所有历史会话保持 cold（R3-M10/§8.1 mounted 判据） |
| T11 | 强制 watcher 降级，新建三级信封文件 | 轮询可发现消息（R3-m07/新 Inbox 扫描器三层遍历） |
| T12 | 目标删除与发送、GC 同时发生 | 无 pending 被静默归档（R3-m08/§9 归档原子性） |
| T13 | 满尺寸合法信封首次回滚 | 不因 `_attempts` 增长而进入 dead（R3-m04/§3.4 内部元数据独立限额） |
| T14 | 两个来源的 handoff 合并投递 | 回信分别保留正确的来源、replyTo 和 contextId（R3-M12/§8.3 投影契约） |

## 11. 决策记录（survey §5 全部 8 条 + 评审新增 6 条；2026-12-11 拍板，2026-12-14 增补 #14，2026-12-15 R4 补边界）

### 拍板状态（2026-12-11，元培）

| # | 决定 |
|---|---|
| #1 | ✅ 按建议（元培口头拍板「desktop 端 spawn 沿用当前的权限策略」）；im 强制 default 保留为未来放开的前置约束 |
| #2 | ✅ 按建议：发前确认默认开 |
| #3 | ✅ 按建议：回信地址随消息携带 |
| #4 | ⏸ **推迟至 P2**：归档联动真实需要 lifecycle 时再定，v1 不动会话记录契约 |
| #5/#6 | ✅ 按建议（排期确认：零记录改动起步；纵向快车道并入 P2-②，跳过旧形态） |
| #7 | ✅ 按建议（默认关，由默认矩阵表达） |
| #8 | ✅ 按建议：mounted 门 per-session 开关默认关（元培明确接受） |
| #9 | ✅ 方案一：CLI 排空对 inbound=ask 只注入无正文占位（准入语义确认后的逻辑必然；占位词法按 R3-m09 收紧为不透明标识） |
| #10 | ✅ 方案 a：新增 `followup` type + `from.kind="user"` + inbound 恒 allow（元培明确接受；豁免前提按 R3-M08 收紧为受信输入面确认） |
| #11 | ✅ 按建议：per-policy 装配，不挂 `enableStopCheck` 实验开关 |
| #12 | ✅ **元培模型（强于 pi 方案 b）**：外部子代理 = **一次性会话、单向**——只发完成通知；「再一轮」= 新 delegate = 新 pi 会话，旧会话仅存审计；父→子投递模型上不存在（非「v1 不做」）；`external` 枚举删除 |
| #13 | ✅ 按建议：`ParentSessionId == to.endpoint` 校验，失败降级 passive；pi 信封走 payload `invocationId` 关联校验（无 ParentSessionId 可查） |
| #14 | ✅ 方案 A（2026-12-14 元培拍板）：无人值守 run 默认装配 `InboxStopPolicy`；chat stop 边界排空 per-session 开关默认关（常驻等事件的会话显式开，与 #8 开关同构存 ui-prefs）；内部子代理形态性排除、P2-② 为明确扩展点；外部子代理结构性排除（#12 不变） |

各条目的【建议】【理由】【备选】【影响面】分析保留如下，供施工回溯。

### #1 唤醒 run 权限档位

- **【建议】**沿用会话存档档位（bridge permissionModes 推导）；im 类强制 default；payload 权限字段只收紧（§5.3/§8.3）。
- **【理由】**default 档下无人值守 run 的权限/ask 帧照常浮 UI（§8.3），兜底已存在；强制保守档会让 full-access 工作会话的 handoff 体验断裂，得不偿失。
- **【备选】**强制 default（最保守，牺牲体验）/ 按消息声明（payload 提权面，防洗白复杂化，已否决）。
- **【影响面】**desktop 投递管线 `--permission-policy` 推导一处；无 CLI 侧改动。

### #2 发前确认（Held 模式）默认开

- **【建议】**v1 默认开（发送端确认 + handoff 默认 delivery=passive 双保险）；信任建立后按 type/per-session 放开 wake。
- **【理由】**误路由代价 = 一次错误无人值守 run（token + 可能改错代码），问一句代价 ≈ 0（survey §4.3）；默认 passive 下误路由实际只产生未读点亮，发前确认主要防 wake 类误发。
- **【备选】**默认关（模型自由发送，靠默认矩阵兜底——哲学门失守风险）。
- **【影响面】**发送端工具（session_send）参数与 UI 确认流；不在总线核心内，属 P2-① 配套。

### #3 完成通知去向

- **【建议】**回信地址随消息携带（from + contextId，回程零发现，survey §3 不变量 5）：`from.kind=session` 时回发送会话信箱；无（如 im 发起）只通知人（`inbox_held`/徽标）。subagent 完成通知回父会话（§3.6 示例二）。
- **【理由】**发送方在消息里声明回信地址，接收方不需要查电话簿；「仅人」「两者」都可用同一机制表达（replyTo 缺省即人可见），无需额外字段。
- **【备选】**固定通知人 / 双发（冗余打扰）。
- **【影响面】**无新增协议字段；仅消费端路由规则。

### #4 记录扩展契约

- **【建议】**lifecycle（active/closed/archived）进 CLI SessionJsonItem 投影；label/doing **不进**（title + 最近预览 + updatedAt 天然新鲜原料，survey §4.4「追永远准确的摘要是必输的仗」）；时机 = CLI 投影变更与 desktop 映射同一 PR 节奏（数据通道纪律）。
- **【理由】**信箱本身已承载协作态（不进核心记录的纪律，survey §4.2）；lifecycle 是投递裁决需要的服务端事实，值得进契约。
- **【备选】**全部不进（v1 零记录改动起步，lifecycle 用「有无 pending + updatedAt」近似）。
- **【影响面】**CLI 契约变更（SessionJsonItem 测试锁定）+ desktop session-catalog 映射跟进，「四处同步」性质，一次做对。

### #5 MVP 范围确认

- **【建议】**确认零记录改动起步：session_list（title + 预览 + updatedAt + bridge liveness）+ session_send（发前确认）+ 本总线 P0/P1 底座 + handoff 接入。本设计即 MVP 的底座前置。
- **【理由】**survey §6 分期与 §4.10.6 P0-P2 已对齐；底座契约先行是「避免两套扫描/清理/消费逻辑」的关键（旧形态废弃的唯一时机窗口）。
- **【备选】**先做纵向快车道再补底座（见 #6，不推荐）。
- **【影响面】**排期。

### #6 纵向后台化快车道（delegate background 变体）

- **【建议】**不单独快车道，作为 P2-② 与横向共享底座（P0/P1）后紧接着落地；survey §4.8 的 `sessions/{父}/inbox/` 信箱形态直接跳过、不实现。
- **【理由】**底座是共同前置，跳过旧形态避免两套消费逻辑（survey §4.10.1 已拍板收敛）；纵向资产（SubagentInvocationResult/invocationId）现成，P2-② 增量只剩信封落盘 + turn 边界排空。
- **【备选】**先于横向 MVP 落地（survey §6 原候选；若底座 P0/P1 被推迟则重新评估）。
- **【影响面】**delegate 家族工具（background 变体参数）、SubagentDispatcher 完成回调接线。

### #7 idle 自动唤醒（哲学门）

- **【建议】**默认关；机制上不设「idle 自动唤醒」独立开关，由 delivery 默认矩阵表达（handoff=passive 保守侧；subagent/scheduler=wake 是用户预授权/父授权语义的例外）；同 contextId 续聊放宽一档且记审计（§6.2）。
- **【理由】**「用户离场后自主接力」是 Phase 2/3 边界（survey §4.8 哲学门）；按 type 差异化默认比全局开关更精确，避免「一刀切关掉 subagent 完成闭环」的误伤。
- **【备选】**全局 per-session 唤醒开关（粒度太粗）。
- **【影响面】**无新增字段；默认矩阵即实现。

### #8 mounted 门默认语义

- **【建议】**提供 per-session 开关、**默认关**：mounted（人在本进程打开过）才可自动接力，cold 永远只被动可见；开关放 ui-prefs（desktop 持有）。
- **【理由】**「重启 = 全库自动接力」是哲学门最具体的失守形态（survey §4.11.1）；默认关让人显式授权哪些常驻会话接受自动接力，与 #7 的 delivery 矩阵正交（两者取交才 wake）。
- **【备选】**无开关（mounted 即允许，仅靠 delivery 矩阵——重启后打开过的会话会自动跑，人可能无感知）。
- **【影响面】**desktop ui-prefs 一项 + 投递流水线三态门判定（§8.1）。

### #9 CLI 排空对 ask 准入的可见性（评审 B-M1 新增，本设计唯一的 Major 级拍板项）

- **【建议】**方案一（保守侧，本文已按此落笔）：CLI 排空对 inbound=ask（im / 未知 type）只注入**无正文占位**（数量、受控 type 枚举、来源类别 + 不透明消息标识，R3-m09），正文不进模型上下文；信封留 pending，由 desktop Held 条（在场时）或未来 CLI 命令（`insighta inbox approve` 之类）处置。
- **【理由】**「人在场」论证只豁免 wake 自动开轮门，豁免不了 ask 的内容可见性门——resume 的对象是会话不是信箱；im 正文未经人过目即注入 = prompt injection 面直达模型，击穿 §5.5「人过目（Held）才可见可唤醒」的最低信任档承诺。占位注入保住 §5.5 语义不变。
- **【备选】**方案二：修改 §5.5 语义为「ask 只管唤醒、不管注入可见性」（CLI 全量注入）——实现最简，但 im 纪律本意（外部内容人过目）被稀释，pi 评审与 Insighta 一致认为不应由 §7.3 静默隐含，需显式接受此语义弱化才可选。
- **【影响面】**§7.3 / §8.4 排空逻辑一处分流；desktop Held 条为 im 类消息的主处置入口（P2-③ im gateway 落地时配套 CLI 处置命令）；若选方案二则 §5.5/§6.1/§6.2 的 ask 语义描述需同步改写。

### #10 followup type 与用户来源身份（评审 R1-M2/M4 新增，第二轮 pi review）

- **【建议】**新增 `followup` type（payloadType `followup.v1`）承接「用户向自己正在跑的会话追加任务」；`from.kind` 枚举增加 `"user"`（方案 a）——语义诚实（来源是人经 desktop/CLI 输入面），且 §8.7 自投递拒绝（只匹配 `from.kind == "session"`）**不用开口子**；followup 的 inbound 恒 allow（§6.2 矩阵加行：`followup | wake | allow`），用户来源豁免 inbound 门——否则会话 inbound=refuse 时用户自己的追加任务被终态化 `failed(refused)`（终态无自动重放，用户消息被审计文件埋葬），inbound=ask 更荒谬（人批准自己刚发的消息）。
- **【理由】**四现有 type 皆非此场景：套 im 触发不可信降级（用户消息被当外部输入扣留，语义颠倒）；套 handoff 自寻址撞自投递拒绝。stop 边界消费点（§8.4b）是它的专属消费路径。
- **【备选】**方案 b：`from.kind=session` + id=self，§8.7 按 type 豁免 followup——少一个枚举值，但弱化自投递拒绝的不变量强度；followup inbound 不豁免的变体已排除（M4 的失败场景不可接受）。
- **【影响面】**§3.4 枚举 + §3.5 注册表 + §6.2 矩阵加行、desktop 发送面（run 存活时输入框入队动作，§8.5 缺口清单加行）、over_limit 失败的 UI 可见呈现（评审 R1-N2：第 33 条 followup 会终态化，desktop 发送端预检先拦，风险低）。

### #11 stop 边界消费的装配门（评审 R1-m5 新增）

- **【建议】**per-policy 装配面：`StopDecisionOptions.Policies` 各策略按**自己的宿主开关**组装，`InboxStopPolicy` 不挂 `enableStopCheck` 实验开关（总线语义不该依赖它）；沿用 `agentConfigOverride is null` 排除子代理（子会话信箱恒空）；档位与 Soft 同构（一次轻推不消费即放行，无 Hard 档 block 预算）。
- **【理由】**`ShouldAssembleStopCheck` 首条件 `enableStopCheck` 默认 false——若照挂，followup 在默认配置下永不消费，总线沦为「只有开了实验开关才有 follow-up」。
- **【备选】**直接并入 `ShouldAssembleStopCheck` 主门（实现最简，但 followup 被 stop-check 开关劫持，语义错位）。
- **【影响面】**`AgentFactory` 装配面小改 + `StopDecisionModels` 注释兑现（"未来 inbox 消息"）；CLI 内核侧改动，desktop 零依赖。

### #12 外部子代理（pi 体系）：一次性会话、单向（评审 R2-F3 发现；元培拍板模型，强于 pi 方案 b）

- **【拍板结果】**外部子代理 = **一次性会话、单向**：只向父代理信箱投一条完成通知信封（`from.kind=subagent`，`from.id` = pi 会话 GUID，无持久化时 = invocationId（Guid "N" 32 hex，比 pi GUID 稳定：后者成功后才存在且失败即 null；**排除文件名 stem 回落值**——含时间戳前缀过不了 `SessionPathGuard`，评审 R2-F7）；payload 携带 `invocationId` 与 `adapterKey` 供 F1 origin 判别与 F2 关联校验）。**外部子代理没有可寻址的持续身份**：不存在「向旧 pi 会话追加指令」——父代理想再来一轮（再 review 一次），是收到通知后发起新的 delegate 调用 = 全新 pi 会话（新 invocationId、新会话文件），旧会话文件仅存审计。机制分工：**总线管通知**（pi 完成 → 父信箱信封 → wake 父会话续跑），**delegate 管派发**（新任务 → 新 pi 会话）。
- **【理由】**与现状零迁移（pi adapter 本就每次 delegate 新 spawn，`--mode json` 到 `agent_settled` 退出，无多轮 RPC——survey §4.8 已拍板）；模型 a（kind=external endpoint）需五处 kind 感知改造且隐含承担未立项的 re-invoke 能力；模型 c（外部不走总线）制造双轨。元培模型把现状升格为协议承诺，比「只发不收」更强：不是「暂时不做收信」，是模型上没有收信身份。`external` 枚举删除。
- **【被否备选】**外部可收（方案 a）：待 pi 侧 re-invocation 立项时重启评估。
- **【影响面】**§1.3 父→子非目标措辞升级（外部模型上不存在）；§3.4 from.kind/from.id 约定；§5.1 信任阶梯注记；`subagent.v1` payload 加 `adapterKey`/`invocationId`；F2 对 pi 信封的处置 = payload `invocationId` 关联校验（无 ParentSessionId 可查）；GC/生命周期零新增（pi 会话目录随父会话管理，现状不变）。

### #13 subagent wake 默认的凭证校验（评审 R2-F2 新增）

- **【建议】**`from.kind=subagent` 的信封投递前校验 `from.id` 能解析为会话记录且其 **`ParentSessionId == to.endpoint`**（`SqliteSessionStore` 已有 `parent_session_id` 列，内部子代理合法流 100% 满足）；校验失败 → delivery 强制降级 passive（或 `failed(refused)`，倾向降级 passive 保守侧）。scheduler 同理需非字段凭证（如仅受信组件写入的目录级约定），v1 至少在 §5.2 信任假设声明其暴露；§5.2 声明扩到 subagent/scheduler 两个 kind。
- **【理由】**「父授权传递」「用户预授权」目前只是叙事——`from.kind` 是声明不是凭证（§5.2 自己承认），对等会话 A 可向 mounted 的会话 B 直写伪 `subagent/` 信封 → 省略 delivery → 矩阵默认 wake → B 自动开轮执行注入内容。现有唯一承重防线是决策 #8 mounted 开关（默认关）+ CLI 排空侧连它都不消费。校验后伪造面收窄到「伪造者需知道真实父子关系且 ParentSessionId 匹配」，成本一行查询。
- **【备选】**仅补 §5.2 声明不做校验（最低限度，pi 评审认为不够——同等暴露的 im 已建纪律，subagent/scheduler 无对等处理是声明层未闭合）；pi 来源完成通知无会话记录可查（无 ParentSessionId），F2-1 判据不可用——其处置随 #12 方案 b 落：payload `invocationId` 与已知委派关联校验，或 delivery 上限 passive。
- **【影响面】**desktop 投递流水线步骤 2/3 之间加校验一步（或并入三态门推导）；§5.1/§5.2/§6.2 描述同步；误杀面 = 未来「跨父协作的 subagent 信封」新语义（v1 不存在）。

## 12. R4 交叉评审处置记录（2026-12-15；评审原文 `inbox-message-bus-review-r4.md`）

Astra 对 19dbb38（v1.1）的独立复核：**16 项全部核实成立、零误报**（10 Major / 4 Minor / 2 Nit）。评审结论「保留方案 A，暂缓把 v1.1 当可直接照写的施工依据」被接受——本轮主文档全部落盘，伪代码推演同步修复（walkthrough v1.2 §9 处置表）；其中 M04 带来一次**被实验推翻的选型修正**（锁文件族 → OS 级句柄锁），W2 回到 P0 拍板项。

| 项 | 核实 | 处置落点 |
|---|---|---|
| M01 四档白名单漏 profile/模板复制 | ✅ 成立 | §1.3 判据重写（按执行身份判定）+ §8.4b 装配门补 profile 排除与父模板清除 + 验收正例（子信箱非空须断言不消费） |
| M02 chat busy 无退出路径 | ✅ 成立 | §7.2 约束段重写：busy 独立结果（claim 立即归还/不计失败/不计唤醒）、写权获取早于 `ChatSession.LoadAsync`、按 kernelId 限频重查兜底 S5b |
| M03 stop 消费顺序写反 | ✅ 成立（伪代码 bug + 语义漂移） | §8.4b 契约升四阶段（评估→认领→确认→放弃），「继续下一轮」≠ Allow；预算独立互不短路；walkthrough §6 同步重写 |
| M04 锁文件族实测否决 | ✅ 成立（本机探测数据） | §3.7 互斥原语重写：探测四例入档、固定协调文件+OS 句柄锁为首选验证、命名互斥备选、持有纪律六条（含非重入拆分） |
| M05 认领令牌缺代次 | ✅ 成立 | §4.1/§4.2：`{c}-{ts}-{epoch}`、ts 只计龄、回收锁内复核代次+到期+终态+接收记录、时间异常保留告警；5 处引用同步 |
| M06 批提交崩溃恢复 | ✅ 成立 | §4.2 契约⑤：批次接收记录=逻辑提交点、done=可恢复投影、恢复对账三分支；§8.2 步8「失败≠未接收」 |
| M07 全局幂等局部查找 | ✅ 成立 | §3.7 第 2/4 条：发布结果四态（source_vanished 不谎报已发送）、全局查找两实现（索引/全域查询）、查实发布记录才报已发送 |
| M08 启动绕过最终裁决 | ✅ 成立 | §8.2 步5 裁决产唯一有效动作、原始 delivery 退出分支判断、pending 非空≠可启动集合非空、held 批准≠自动启动、refuse 不点亮 |
| M09 删除交错吞迟到发布 | ✅ 成立（R3-m08 升级兑现） | §9 孤儿段逐文件归档+空目录非递归删除；删除联动补临界区内复核+目标级短锁+`target_deleted`/`target_absent` 双码分离 |
| M10 子会话回信不可达 | ✅ 成立 | §5.2 新条目：收件资格以可消费主会话为准、回信逐条解析（禁批次级固定地址）、H2 不豁免 #2/#10 |
| m01 #8/#14 开关混同 | ✅ 成立 | §1.3：两把开关按 kernelId 分立保存、独立 chat 走中立策略源、初建与 /model 重建均重读 |
| m02 「全程可见」承诺 | ✅ 成立 | §1.3 降级为条件承诺：新增实时注入显示，或如实承诺「回放可见、实时静默」 |
| m03 回执触发回执 | ✅ 成立 | §8.7：终结回执一次性（不自动互答）、计数只算成功启动的 run、真人清链计数与人工恢复清暂停计数作用域分立 |
| m04 cold 旧判据残留 | ✅ 成立 | §8.1 cold 行与推导次序修正（显式激活记录判据、句柄映射只寻址、T10 断言分类为 cold） |
| R4-N01 §3.7 编号重复等 | ✅ 成立 | 编号修复（两个「4.」）；§11 标题统计更新；#2/#5 对应关系在 walkthrough 导言澄清 |
| R4-N02 「推演成立」口径 | ✅ 成立 | walkthrough 导言改三档口径（已展示时序 / 仅有契约 / 待故障验证），H3 不再表述为「已回写正文」 |

**P0 拍板项（R4 明确要求实验后定）——实验已完成（2026-12-15，`D:\test\w2-lock-experiment`，20/20 通过，报告见该目录 `EXPERIMENT-REPORT.md`）**：四类故障全部验证——强杀持有者（taskkill /F 后锁立即干净释放，双向）、活持有者竞争者按年龄永不误取（三次重试全 BUSY，仅 kill 后可取）、同毫秒归还重取成功、写半截被杀后锁照常可取且内容损坏不承载业务（批次接收记录走 tmp+rename 原子发布完好）。**关键技术结论**：① Node 22 经 koffi 原生绑定调 `kernel32.LockFileEx` 与 .NET 同语义互斥成立（E1/E2a/E2b 双向），desktop（Electron）可装原生模块——跨运行时统一持锁语义可行；② LockFileEx 区间锁与 FileShare.None 独占打开互为有效检测（E2c/E2d 双向），但 libuv 不暴露 share mode，**Node 侧无法持「独占打开」锁——持锁语义必须统一到 LockFileEx**，检测协议仅作降级兼容面；③ 崩溃恢复由内核兜底，**「超龄 GC 清锁」机制整体取消**，锁文件零字节、不设年龄回收。**推荐拍板：采纳「固定协调文件 + LockFileEx 字节区间锁」（Node 侧 koffi 绑定），实现注意 open 用共享模式、互斥完全由区间锁承载（混用 FileShare.None 打开会把「打开」也变成门槛，实验第一轮已验证此坑）。**（已拍板：2026-12-15 元培确认采纳，§3.7 已定稿）**
