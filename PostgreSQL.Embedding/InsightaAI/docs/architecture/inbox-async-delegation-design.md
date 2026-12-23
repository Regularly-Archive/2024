# Inbox Phase 2：异步委托与 Follow-Up 收件箱

> 状态：v0.19（2026-12-23，Codex 三轮签收 needs-changes 处置（锚点分段重建版）：**真阻塞 2 项**——① manifest 单一裁决落实到两条消费入口（批处理扫描与 resume ReceiveAsync 均在租期判断与 Message.Id 分配之前查 manifest；过期 claim 经 resume 触达不再自动等于可重新消费）+ §9③ 补两处中断与 resume 入口验收；② 重发意图先行——登记原子落 resendTarget 标记、按标记幂等收尾，「新信封已入队、登记尚未切换」中断不二次生成 ULID + §9⑪ 新增验收。其余设计层可闭项：§9⑩③ 探活验收同步 OS 直查口径；m-2 验收统一 enqueuedAt/mtime 回退口径；m-4 批量补登记明确为会话锁内短提交；m-5 上限软限语义；m-6 follow-up 反馈路径明确；n-1 §9⑧ 引用层级修正；n-3 §8.7 微信残留同步 sender 元数据；n-2 登记轴 delivery 改名 notifyState；n-10 附录判定语义钉死。历史：v0.18（deepseek 轮处置）← v0.17/17b（Codex 二轮签收 + pi 复核 N1-N4）← v0.16/16b（Codex 签收一轮）← v0.15（pi 验证轮）← v0.14（Codex 复核）← v0.13（Codex 首轮，commit 46dd0d5）← v0.12 及更早（pi 六轮 + 元培人工四轮）。评审轨迹：pi 六轮 + 元培人工四轮 + Codex 五轮 + pi 验证与复核三轮 + explorer 业界对照八家 + deepseek 本地轮（第三视角）。**注：v0.14-v0.19 段落为事故后锚点分段重建（源：deepseek 会话 313 行 v0.17b 基座 + Codex 锚点内容补全 + 会话 diff 精确重放），§9⑩ 行 ④-⑨ 子项与附录 A 尾部为低置信回填——待 pi 复核确认**
> 前置：`inbox-message-bus-design.md` v1.2（Phase 1 已落地）、`inbox-handoff-phase1.md`、`refactor/inbox-abstraction`（ILocalInbox 端口）
> 目标读者：InsightaAI 贡献者；拍板人：元培

## 1. 背景与目标

Phase 1 交付了被动收件箱：信封投递、两阶段收据、租期、幂等、审计、resume 消费。但委托（delegate）仍是**同步阻塞**的——主代理发起 `delegate` 后，工具调用一直挂到子代理（或 pi 外部进程）完成，期间主代理不能做任何其他推理。`delegate_batch` 的并行只是「同时等 10 个」，阻塞本质未变。

Phase 2 的目标是一句话：**主代理派活后回去干自己的事；活儿干完，结果变成一条收件箱消息；主代理在自然的停顿点接过来处理；没处理就排队；会话中断了，下次回来有人问它要不要接着办。**

终局形态（元培愿景）：Codex 作为外部子代理接入——Insighta 发起 review、Codex 领任务、完成后发消息回收件箱、desktop 工作台扫描收件箱并自动衔接——形成跨引擎的异步协作闭环。本文档交付其中协议与主链部分（2a），唤醒与宿主化作为路线（§6）。

## 2. 现状盘点（全部为已建成设施）

| 设施 | 位置 | Phase 2 用途 |
|---|---|---|
| 完成通知桥 `NotifyParentAsync` | `CliSubagentDelegationHandler` → `ILocalInbox` | 异步任务的「活儿干完了」回执通道 |
| 收件箱排队 / 租期 / 幂等 | `HandoffInbox` | 「没空处理就排队」的语义载体 |
| resume 消费 | `RunApplication`（显式 `--session` 时 `ReceiveAsync`） | 跨 run 的延迟消费 + 孤儿对账入口 |
| StopDecisionPipeline | `Agent`（模型自然停止 → todo 检查 → SystemInjection 轻推） | §4 follow-up 扫描的挂载点 |
| SystemInjection 注入 | `Message.Source` + user-role reminder | follow-up 提示的注入机制（存储保留、UI/回放投影过滤、LLM 上下文可见——模型消费 reminder 的语义已验证） |
| 静态预授权 | Subagent Profile（Silent 审批、工具收紧） | 异步子代理无人值守的授权姿态 |

**结论：Phase 2 新增三块——「异步派发语义」「follow-up 扫描挂载」「origin 三值分流与 human 物化通道」（物化消息进 LLM 上下文、UI 正常气泡，与 SystemInjection 的投影过滤正好相反），其余是既有设施收网。**

## 3. 异步派发语义

### 3.1 接口形态

现有工具为 `delegate`（参数 `delegations[]`，单任务与批量同构，P2 对齐）。`wait` 定义为 **`delegations[i].wait`**（条目级，默认 `true`，现有行为不变）：

- `wait=true`：现有同步语义，完整子代理结果直接作为 ToolResult 返回。
- `wait=false`：立即返回：

```json
{ "taskId": "<guid>", "childSessionId": "<id>", "status": "dispatched",
"note": "The task runs in the background. Its completion arrives as an inbox message; keep working." }
```

`taskId` 同步登记到会话目录的**派发登记表**（见 §5.2），**登记成功落盘后才返回 `dispatched`**——登记写失败时该路返回同步错误，保证「每个 `dispatched` 承诺在磁盘上有对应条目」（P1-3）。回执 `status` 是派发承诺态，与登记表 `execution`/`notifyState` 持久双轴（§5.2）不同层：前者是工具调用的即时返回值，后者是对账证据源。

**与 `notify_parent` 的组合**（P2）：`wait=true` 现状不变；`wait=false` + `notify_parent=true` 是异步主路径（完成信封 → follow-up/resume 消费）；`wait=false` + `notify_parent=false` 为纯后台（完成无信封，仅对账可见）——组合在工具描述中向模型说明。

**边界**：整批 schema 校验失败 → 整批拒绝；单路目标查找失败 / 参数非法 → 同步硬错误、单路失败不传染（现有语义）；派发成功后的运行期失败不再同步报错，一律走失败信封——两段失败归属以派发动作为界。

### 3.2 执行模型

- `wait=false` 时派发动作立即返回，任务转入**后台执行**（执行者模型见下），主代理下一 round 正常继续推理。
- **执行者模型（v0.9 重设计，元培 P1-1）**：run 完成一轮即发 `run.completed` 并退出，父回合**不能**充当后台任务的存活保障——「父回合先结束、子任务后完成」是 run 通道的**正常路径**而非异常。任务持有者为以下二者之一：
- **M-h（宿主持有）**：IPC 宿主（desktop）常驻，后台任务生命周期归宿主管理，宿主退出才落入分支 B 对账（§5）。2c 形态的前置落地。
- **M-p（独立执行进程持有）**：派发时 spawn detached 执行进程持有子代理生命周期并负责完成信封发布；父 run 退出不影响已 spawn 的执行进程。pi 外部进程本就独立存活，执行进程只负责事件流消费与信封发布。
- 实施顺序已拍板（§8.8）：**M-h 优先，M-p 为 run 直跑兜底**。**验收必测：「父回合先结束、子任务后完成」→ 完成信封照常落盘 → resume/follow-up 可读**。
- 并发闸门（SemaphoreSlim(4)，元培拍板沿用）覆盖**实际执行期**——从子代理真正启动到 settled，而非仅派发动作（P2）；排队中的任务由执行者调度启动。
- **CancellationToken 来源**：执行者内不得复用派发时的工具 CT（作用域已结束），挂接执行进程生命周期 token；登记更新的失败处理独立于发布 try 块（§5.2）。
- **后台结果接回脱敏与 artifact 管线（元培 P1-6）**：同步路径的子代理输出经 `ToolResultProcessor` 脱敏后落 artifact；异步路径经过该管线的只有 `dispatched` 回执——后台完成时**必须显式走同一管线**：结果（成功 preview / 失败详情）脱敏 → artifact 落盘 → 完成信封只携带脱敏 preview 与 artifact 引用。混批中每个 `taskId` 独立落盘、独立引用。

### 3.3 审批姿态（约束，非选项）

异步子代理无人值守，审批**强制 Silent**（不透传弹窗——父代理可能正在别的工具调用里，弹窗无人在场）。执行能力沿用宿主 deny_list 继承 + Profile 收紧的既有约束。`wait=false` 且宿主为交互式 chat 时，派发前由 TerminalPermissionHook 正常审批的是**派发动作本身**，不是任务内部的工具调用——这一句要在工具描述里向模型讲清楚。

**chat 的异步派发可用性（澄清与 §4.4 的矛盾，元培 P1-7）**：chat 主代理**允许** `wait=false` 派发（派发动作经终端审批，无碍）；不开放的只是 **follow-up 扫描**（§4.4）——chat 的完成信封靠对账兜底，新完成信封的交付需显式 `run --session` 接收（chat 自身 resume 走 reconcileOnly、无交付路径，§3.5 M8 修正）。完整能力档位见 §3.5。

### 3.4 深度与复用

深度 1 约束不变（异步子代理同样不能再 delegate）；`agent_id` 省缺克隆、命名定义查找、pi 外部通道全部照旧。**pi 通道天然适合异步**：进程独立、`--mode json` 契约稳定，事件流消费从「阻塞到 settled」改为**执行者后台消费到 settled**（§3.2）。pi 的任务关联键为信封 `payload.invocationId`（== 登记表 `taskId`）——`senderId`（pi 自报会话 UUID）与 invocationId 不总相等，只作兜底证据，不做关联主键（元培 P1-2）。

### 3.5 能力矩阵（元培 P1-7）

异步完整能力 = 派发 + 后台执行 + 完成信封 + follow-up 扫描 + 对账，按宿主档位给矩阵：

| 宿主 / 档位 | 后台执行 | 完成信封 | follow-up 扫描 | 对账 |
|---|---|---|---|---|
| run IPC（desktop 宿主，M-h） | ✅ 宿主持有 | ✅ | ✅ 强制装配（§8.9） | ✅ |
| run 直跑（M-p detached） | ✅ 执行进程持有 | ✅ | ✅ 强制装配（§8.9） | ✅ |
| run FullAccess（Hard 档） | ✅ | ✅ | Hard 预算：与 Soft 同构，轻推上限 1 次/turn 独立计数，越界放行走 `ReasonHintForAllow()`（沿用 Hard 纪律） | ✅ |
| chat（desktop 宿主在场） | ✅（任务归 M-h 宿主持有） | ❌（无交付路径——reconcileOnly 仅补签收；新完成信封需 `run --session` 接收） | ❌（§4.4） | ✅ reconcileOnly |
| chat（纯终端，无 desktop） | ❌（无执行者，`wait=false` 按「能力缺失」报错） | ❌ | ❌ | ✅ reconcileOnly |
| 非 Windows 宿主（现未注册本地 inbox） | ❌ | ❌ | ❌ | ❌ |
| --profile（宿主静态预授权） | ❌（任务不落执行者） | ❌ | ❌（**不继承**主 run 的强制扫描，§8.9） | △ reconcileOnly 仅补签收（无父地址不登记派发；**零新消费**——不注入、不移出非收据项，§9⑩⑧） |
| 内部子代理（delegate 派生） | ❌ | ❌ | ❌ | ❌ **零接触**——不扫描、不补签收、不取走任何条目（§9⑩⑧；与 --profile 的 △ 区分，v0.17 拆行，Codex 二轮签收） |

**chat 交付路径说明（v0.13，Codex M8）**：chat 的 resume 消费走 reconcileOnly——它按登记表补签收、报对账结果，**不消费新信封**；只使用 chat 的用户即使反复 resume 也收不到刚排队的完成信封，需显式 `run --session <id>` 接收（矩阵如实标注，不做静默补齐）。**消费档位枚举（v0.18，deepseek m-7）**：`InboxConsumptionMode { Deliver, ReconcileOnly, None }` 显式枚举替换 `reconcileOnly` 布尔——run 直跑 / FullAccess = `Deliver`（强制扫描 + 消费交付）；chat = `ReconcileOnly`（按登记补签收 + 报对账，不消费新信封）；--profile = `ReconcileOnly` 且无派发登记（△ 仅补签收）；内部子代理 = `None`（零接触）。`HandoffInbox.ReceiveAsync` 按 mode 分支，调用点按宿主传参。**消费档位枚举（v0.18，deepseek m-7）**：`InboxConsumptionMode { Deliver, ReconcileOnly, None }` 显式枚举替换 `reconcileOnly` 布尔——run 直跑 / FullAccess = `Deliver`（强制扫描 + 消费交付）；chat = `ReconcileOnly`（按登记补签收 + 报对账，不消费新信封）；--profile = `ReconcileOnly` 且无派发登记（△ 仅补签收）；内部子代理 = `None`（零接触）。`HandoffInbox.ReceiveAsync` 按 mode 分支，调用点按宿主传参。**受限入口边界**：--profile 与内部子代理不继承普通主 run 的强制扫描，也不获派发登记与父地址——`wait=false` 在这些档位直接报错（下方「能力缺失时的派发行为」），不存在「受限宿主悄悄取走消息」的路径（§9 负例锁行为）。**chat 后台任务的执行者归属（v0.14，Codex 复核 M8）**：chat 无常驻执行进程，`wait=false` 派发的任务由 **M-h 宿主持有**（desktop 在场即宿主）；纯终端 chat（无 desktop）无执行者 → 按「能力缺失」派发报错，不产生孤儿；chat FullAccess 同样无终端审批钩子（`ChatApplication` FullAccess 分支）亦无执行者，行为一致。

**完成衔接边界（元培 §3.2 评审补充，非矩阵列）**：run 协议是无状态的——父回合正常结束后父进程已退出，**信封落盘 ≠ 父会话醒来**。子代理完成时若父回合已结束，通知只能躺队列等下次 resume/follow-up；要让父会话「实时接上」，需要 **desktop 宿主唤醒**（信封 `Delivery=wake`——Phase 1 信封协议的投递动作值，与 §5.2 登记表 `delivery` 状态轴同名不同物；2b 路线的前置能力）。按宿主分两档：IPC 宿主场景**衔接条件就绪**（宿主常驻），唤醒动作随 2b 落地；run 直跑场景完成信封只保证「可达」（下次 re

**能力缺失时的派发行为**：`wait=false` 在无 inbox / 无执行者的宿主上**派发前探测、直接报错**（同步工具错误），绝不静默降级为 `wait=true`——降级会让模型以为后台运行而实际阻塞，破坏推理预期。

## 4. Follow-Up 收件箱扫描

### 4.1 挂载点与时机（元培拍板：任务收尾时，非 turn 开始时）

挂载在 `StopDecisionPipeline`：模型自然停止（无 tool call）→ 现有 todo 检查之后、放行之前 → **扫描本会话 endpoint 的 queued 信封**。

**闭环时序（元培拍板收敛：新信封零特殊逻辑）**：
T0  新信封到达 → 入队 queued（现有 SendAsync，无新机制）
```
T0  新信封到达 → 入队 queued（现有 SendAsync，无新机制）
T1  turn N 开始：无主动动作——积压经上一轮注入/物化或 resume 消费已在模型上下文
T2  模型处理已在史的消息；期间新信封继续到达，入队不动
T3  模型自然停止 → 管线扫 queued → 非空（含 T2 新到的）→ **human 信封按 FIFO 物化为 user message，机器信封（self/system）合并注入一条 reminder 置尾作「本批次工作清单」** → 接起来处理
T4  处理完再停 → 本轮放行（turn 级预算）
T5  若 T3 中又派了新异步任务（running）→ 不阻塞停止 → 完成信封等下一轮
```

新消息从到达（T0）到被处理（T3）**通常**最多延迟一个当前回合：没有调度器、没有唤醒、没有定时器，turn 开始不需要任何新代码——「停止时看一眼队列」就是接起任务的全部机制。**v0.13 修正（Codex M5）**：不承诺硬上限「最多延迟一个回合」——合法超预算批次（见下「反馈长度边界」的索引出口）会按轮次逐步消化，队列清空时点取决于批次大小与注入预算，这是诚实的边界而非缺陷；
- **机器信封的消费出口（评审补洞）：注入即摘除（Ack）**——但运行中消费**不能直接复用现有 `ReceiveAsync`**（它「写历史 + 签收」一步到底；当前轮 `AgentLoop` 用的是已加载上下文，直接调用会产生「已签收、模型当轮看不到」，走常规上下文追加又会重复落盘——元培 P1-4）。**运行中提交协议（v0.13 五步，Codex M4 补批次原子点）**：
- 有新信封 → **按 §4.2 三值分流处理**：机器信封（self/system）摘除并合并注入一条 `<system-reminder>`（`Source=follow_up`，机制细分见 §4.6——存储保留、UI 投影过滤、LLM 可见），human 信封物化为 user message；模型接着处理；
- **机器信封的消费出口（评审补洞）：注入即摘除（Ack）**——但运行中消费**不能直接复用现有 `ReceiveAsync`**（它「写历史 + 签收」一步到底；当前轮 `AgentLoop` 用的是已加载上下文，直接调用会产生「已签收、模型当轮看不到」，走常规上下文追加又会重复落盘——元培 P1-4）。**运行中提交协议（v0.13 五步，Codex M4 补批次原子点）**：
1. **认领**——准入与轻推预算确定后挂租期；未获预算的信封不认领、留队。**认领前退出的三个边界（v0.13，Codex M4）**：最后一轮（MaxRounds 收尾）、空文本止损、预算耗尽——三者均先于认领退出，不产生新承诺；
2. **映射**——每个信封固定到持久化 `Message.Id`（两阶段收据固定 id 先例见 Phase 1 handoff 记录 `inbox-handoff-phase1.md` 的收据与终态写入段落，实现见 `HandoffInbox`；n1 修正：原引用误指 §4.2 来源分流）；
3. **原子提交整批（v0.13 新增，Codex M4）**——会话写锁内：一次固定全批「信封 → Message.Id」映射 → 历史单次落盘，任一封写失败整批不落盘。**半批提交结构性不可能**——逐条提交 + 尾补合并 reminder 的旧方案在中途失败会留下半批历史，废除；
4. **上下文注入**——已提交对象加入当前轮上下文，**不触发追加回调**（无双写）；
5. **逐封签收**——Ack 摘除；单封签收失败靠租期过期回队，重放按 `Message.Id` 映射幂等跳过已落盘信封、只补签收。
崩溃窗口由整批原子 + 幂等重放覆盖：「历史已写、部分签收」重启后补签收、不重复注入。**压缩警示（v0.13，Codex M4）**：上下文压缩会重写 `messages.jsonl`——「提醒永久入史、按 ID 回查」的承诺**不能由注入历史承载**；长期回查证据在收据审计 + artifact 引用层（压缩碰不到），注入历史只保证当轮可见。**批次确认与压缩的竞态（v0.14，Codex 复核 M4）**：若整批已提交、某封收据未写完时压缩改写历史并移除了对应消息，重启后按 `Message.Id` 重放找不到锚点 → 误判未投递而重复注入。修复：**batch manifest 三态化**（v0.17 重设计，Codex 二轮签收仍阻塞：v0.16 同锁连续写仍有「历史 fsync 完成、manifest 未写」的中间崩溃——租期回队触发重放而压缩可能已移除唯一 `Message.Id` 证据）。manifest 每条 `{envelopeId, Message.Id, 信封引用, state}`，`pending → confirmed` 两态：**步骤 3 = 会话写锁临界区内「manifest 落盘（pending）→ 历史追加 fsync → manifest 置 confirmed」**。重放判据：`confirmed` → 已投递（幂等跳过）；`pending` → **由 manifest 驱动重放**——提交中断的批次信封不回队（租期不再驱动），从 manifest 信封引用取内容补写历史后置 confirmed。**pending 分支幂等规则（v0.17b，pi 复核 N1）**：补写前先按 manifest 内 `Message.Id` 查历史在场——**在场 → 直接置 confirmed（零补写）**，封死「历史 fsync 已完成、confirmed 未置」崩溃后的重复注入窗口（pending 恰恰保证消息必在历史，此查即命中）；缺席 → 补写后置 confirmed，「补写后、置 confirmed 前」再崩由同一幂等兜住；无 manifest → 收据审计 → 历史 `Message.Id` 在场（三级降级，旧会话兜底）。**信封引用解析（v0.17b，pi 复核 N2）**：引用按 envelopeId 在队列与归档目录（`.done`）**双查**——pending 批次信封可能被另一消费路径正常消费归档（resume `ReceiveAsync`、`.failed` 归档常态），引用失效时回落「历史 `Message.Id` 在场」判据（resume 消费同样写历史）。**单一裁决者（v0.18，deepseek M-1）**：manifest 条目优先于一切租期判断——manifest 落盘 pending 即视为该信封的 claim 终结（信封不回队、租期不再驱动）；残留 claim 文件无害，租期回收逻辑对 manifest 有记录（任意态）的信封**跳过回收**，避免同一信封被「manifest 重放」与「租期回队」两条路径同时触达（多进程模型下同样成立：重放前按 manifest 幂等互斥）。**入口全覆盖（v0.19，Codex 三轮阻塞）**：两条消费入口——§4.1 批处理扫描与 resume `ReceiveAsync`——都在**租期判断与 `Message.Id` 分配之前查 manifest**：有记录（任意态）的信封不进入普通消费路径（`confirmed` → 补签收即跳过注入；`pending` → 按 manifest 驱动重放补写，不分配新 id）；无记录才按原路径认领。**过期 claim 经 resume 路径触达时同样先查 manifest**——租期过期不再自动等于「可重新消费」。manifest 每条加 `claimedAt` 供审计。**单一裁决者（v0.18，deepseek M-1）**：manifest 条目优先于一切租期判断——manifest 落盘 pending 即视为该信封的 claim 终结（信封不回队、租期不再驱动）；残留 claim 文件无害，租期回收逻辑对 manifest 有记录（任意态）的信封**跳过回收**，避免同一信封被「manifest 重放」与「租期回队」两条路径同时触达（多进程模型下同样成立：重放前按 manifest 幂等互斥）。**入口全覆盖（v0.19，Codex 三轮阻塞）**：两条消费入口——§4.1 批处理扫描与 resume `ReceiveAsync`——都在**租期判断与 `Message.Id` 分配之前查 manifest**：有记录（任意态）的信封不进入普通消费路径（`confirmed` → 补签收即跳过注入；`pending` → 按 manifest 驱动重放补写，不分配新 id）；无记录才按原路径认领。**过期 claim 经 resume 路径触达时同样先查 manifest**——租期过期不再自动等于「可重新消费」。**压缩约束**：只清理 confirmed 批次的消息，pending 批次保留至置态。trade-off 显式：**宁可多查、不重复注入**；无 manifest 的旧会话维持收据判据。摘要行与信封 id 随 reminder 入史，模型当轮未展开处理也不丢失（下一 turn 仍可按 id 读 artifact 详情）。注入失败（写盘异常）不签收——manifest 停在 pending，由 manifest 驱动重放兜底（v0.18 修正：原「租期过期回队」表述是 manifest 出现前的旧机制残留，与「pending 不回队」矛盾，deepseek M-1 指认）；Soft 闸门已被本 turn 消费时信封不认领、保留在队列。**租期复用（Codex M4）**：10 分钟租期兼作无主 claim 的回收阈值——仅回收无有效锁持有者的 claim，仍持锁的提交者不受影响；
- **反馈长度边界（元培 P1-4，v0.13 出口，Codex M5；v0.18 口径修正，deepseek m-6）**：todo 轻推截断 700 字符（`TodoStopPolicy.MaxFeedbackLength`，todo 轻推专用常量、非 pipeline 通用值）；follow-up 反馈走独立配额——**经同一 `StopDecisionPipeline` 反馈注入入口**（与 todo 轻推共用投影路径），配额为**独立常量**（实施时新增，不复用 todo 的 `MaxFeedbackLength`）；索引行是定位行、不属于反馈内容，不受截断（v0.19 路径明确，Codex 三轮）——截断注入会让模型看到半截信封摘要、误以为已读全文。**合法长通知的滞留出口（v0.13）**：合法但超限的信封（如 8 KiB system 通知）持续留队会永久堵死 FIFO 队首——注入前**全文落盘** `inbox_overflow/{envelopeId}.txt`，上下文只放**索引行**（id / summary / 全文路径），随后正常签收摘除。上下文预算受控、全文 `read_file` 可查、队列不再滞留；单批总量超预算
- 模型处理完再次停止 → **本轮放行**：轻推预算是 **turn 级**（`StopDecisionPipeline` 每 turn 重建，`_nudgeCount` 是实例字段）；队列已因注入/物化清空，无积压；若模型未处理已入史的信封内容，属模型自主决策（reminder 当轮在史；跨轮回查走收据审计与 artifact，见上方压缩警示），不是机制漏洞；
- 扫描为空 → 直接放行；
- **不变量：running 后台任务不阻塞停止**——策略严格只扫 queued 信封；模型派完任务立即停止必须放行，新任务的完成信封由下一 turn 停止或 resume 消费。

**与 todo 轻推的交互（同预算合并）**：todo 清单检查与收件箱扫描共用 `StopDecisionPipeline` 的 Soft 闸门（`_nudgeCount`）。拍板：**聚合为一条合并提醒**——todo pending 清单与信封摘要拼进同一条机制注入（Source 取值规则：含 todo 部分时 = `todo`——轻推是触发本体、信封摘要为搭载内容；纯信封无 todo 时 = `follow_up`。§4.6），共享预算因此成为正确行为（预算耗尽时两者同时放行，不会出现一方饿死另一方）。**路由信息保留（v0.13，Codex m1）**：Source 只承载机制含义

**不扫描的边界**：MaxRounds / MaxRoundsUnfinished 的强制收尾不触发 follow-up（收尾就是收尾，不让信封把最后一轮拉长）。

### 4.2 来源语义与两条通道

**三值 origin，「真人物化、机器注入」两通道（元培拍板，v0.9 收紧）**——通道的真正判据是**来源是不是真人且可信**：机器通知一律注入；真人消息经宿主验证后才物化（P1-5 信任模型：`session_send` 的正文由模型编写、用户确认的只是发送动作，长正文仅展示预览——模型可写内容物化为用户气泡 = 错误归因 + 伪造用户输入面）：
|---|---|---|
| origin | 本质 | 通道 |
|---|---|---|
| `self`（agent 派的任务完成回执） | 系统通知 | **`follow_up` 注入摘要**：type/id/summary 一行，模型按需 `read_file` 读详情（全文是 artifact/子会话内容，本就不适合内联） |
| `system`（webhook / 监控告警等机器通知） | 机器产生，非真人（origin 仅定义消费侧语义；产生侧调度器/触发器不在本文范围，Phase 2a 不引入定时任务能力） | **`follow_up` 注入**：通知本身即全部信息且通常短，默认内联全文；**超限例外（v0.13，Codex M5）**：本批注入预算装不下时走 §4.1 长通知出口——全文落盘 `inbox_overflow/{envelopeId}.txt`、上下文放索引行，不允许无出口滞留。协议 `MaxBodyBytes=8KiB` 在**投递侧**校验（超限拒收），消费侧不存在超长场景；>8KiB
| `human`（IM 消息 / 真人来信 / 另一会话的用户转发） | 用户输入，只是迟到 | **双条件才物化**（`origin=human` 且**宿主验证** `humanVerified`，见下）：信封 payload 以 user role 追加进会话历史（无 `Source` 标记、无 system-reminder 包裹），内容组装来源标注 `[<sender 元数据描述> · <信封id>] 原文`（如「张三的微信消息」——按信封 payload 元数据的 sender 描述填充，不硬编码具体 IM 形态，v0.18 修正，deepseek n-3；内嵌信封 id 兼作幂等/对账锚（§8.7）；显示名走 payload 扩展）；UI 正常气泡呈现；**物化后发携带同一 Mes

真人消息以「关于用户消息的通知」形式注入是语义错位——摘要降级 + read_file 两跳纯属多余，原文直进历史零损失。**用户可见性是 agent 行为可解释性的前提**：消息以 `[xxx 的微信消息 · <id>] …` 出现在会话里，用户看得见有人来信，agent 随后的响应动作就都在上下文里可解释——这与 Phase 1「所有工作可审计」一脉相承。

**inbound 裁决（v0.9 新增；v0.13 证据链强化；v0.14 信任锚重设计，Codex 复核 M6 not-resolved → 修复）**：物化的准入条件是 `origin=human` **且** 宿主验证。验证机制已拍板（§8.10）：**desktop IPC 宿主为可信输入面**——宿主发起的 handoff 发送时标记验证；`session_send` 模型转发与一切存量信封不标记 → 走投影注入（带来源标注、原文保留）。

**信任锚 = 宿主持有的验证注册表，payload 字段只是发送方声明（v0.14，Codex 复核：v0.13 证据链与 `humanVerified` 同放 payload，发送方两个路径读到的都是可填字段，字段一致不能证明可信——判据彻底换位）**：

- **注册表**：desktop 宿主进程持有验证注册表（宿主批准发送时写入 `{envelopeId, sender, contentHash, verifiedAt}`——contentHash 为**物化内容规范化摘要**：参与物化的全部字段（Summary、Body、Refs 描述）的规范化 JSON hash；合法 handoff 可只有 Summary 无 Body、只绑正文字段会漏验，v0.16，Codex 签收轮 M6）；消费路径物化前经 **IPC 实时查询**（形态参照 run IPC ask 通道；**进程身份校验是本设计的新建要求**——现有 `IpcAskChann
- **绑定三元组**：envelopeId + 发送者 + 物化内容规范化摘要（contentHash，同上）——任一参与物化的字段验证后被改动 = hash 不符 = 降级；
- **payload 降级**：`humanVerified` / `verifiedAt` / `hostEndpoint` 仅作展示与审计提示，**不作判据**。两个负例：①「字段齐全但注册表无记录」→ 投影注入；②「注册表命中但 hash 不符（任一物化字段改动）」→ 投影注入 + Warning 日志（§9⑥）；
- **诚实降级**：M-p / 无宿主场景无查询通道 → 一律投影注入，不猜、不缓存（注册表查询是实时一致性来源，缓存 = 把判据降回 payload）；
- **威胁模型边界（与 Phase 1 信任边界 §5.1 同源）**：同机同用户权限下本地验证链存在理论上限——模型可写文件，但无法伪造宿主进程内存与经身份校验的 IPC 应答，这是 Phase 2a 能给出的最强保证；更强隔离（独立账户 / 权限边界）超出 Phase 2a，记录为已知边界。

**Phase 1 内容字段保留（元培 P2）**：现有 handoff 信封支持仅 `summary`、附引用文件、带回信链——human 通道物化与投影注入都必须保留这些字段（引用文件随标注列出，回信链指针进 payload 元数据），不得在分流时丢弃。
- **入队排序键 `enqueuedAt`（v0.13 新增，Codex m2）**：信封入队时由 inbox 写入本地时刻（ISO 8601），与派发侧 `dispatchedAt` 分离。**协议地位（v0.18 明确，deepseek m-2）**：Phase 2 新增信封字段——`Handoff` 构造加参、`IsValid` 放宽为可空校验（缺失时排序回落文件 mtime）、`MaxBytes` 预算重算含此字段；不是既有 `CreatedAt` 的别名（发布构造 ≠ 入队时刻，重试信封二者可差数轮）——完成顺序 ≠ 派发顺序；两条消费路径（§4.1 扫描 / resume）统一按它排序，实现跨类型目录的全局 FIFO。
**处理顺序：FIFO，先处理历史积压（元培拍板；v0.13 排序键定义，Codex m2）**。**排序键 = 信封 `enqueuedAt`（入队时刻，两条消费路径统一）**：Phase 1 按类型目录逐个扫描、同目录按文件名排序；Phase 2 若直接按预分配 ULID 跨目录排序，得到的是**派发顺序**——早派晚完的任务会排在先到通知之前。信封入队时写入 `enqueuedAt`（写入时刻，非派发时刻），扫描路径与 resume 消费路径统一按它排序，并列按 envelopeId 字典序兜底，杜绝两路径顺序分歧。① 饿死防护——异步完成信封持续到达时，「先处理新的」会让积压永不落地，违背 §1「没处理就排队」的承诺；② 因果链——「review → 按意见改 → 再 review」类串行派发的完成顺序就是链条顺序，倒序处理会让模型看到「改完了」却不知道依据；③ 与 §7「排队即 FIFO」既有拍板一致。「先处理历史」的代价近零：新信封只是排队等下一轮，完成回执不会因晚读失效。积压过大时的展示层截断（只列最近 N 条 + 「另有 M 条更早的」）作为候选，实弹看积压频率再定，不预先实现。
- `self`：注入摘要文案——成功「你派出的后台任务完成了」、失败「你派出的后台任务 X 失败了（原因摘要）」；失败是否重派问用户；
**批量语义**：一次扫描物化该批次全部 queued human 信封，沿用 resume 消费的 4 封上限先例（上下文预算保护，余量留队列）；多条物化保持独立 user 条目（审计粒度），若 adapter 对连续同 role 有合并行为再议投影层处理。物化后队列空 → 下次停止直接放行，无循环。
- `human`：**origin 推导 ≠ 物化准入**——推导只决定「可能的通道」，物化还需宿主验证（`humanVerified` + 持久化验证记录，§4.2 inbound 裁决与证据链三要素）；未验证或证据缺失的 human 走带来源标注的投影注入。origin 与 sender 元数据保留供审计与展示；
**两条投递路径同一分流（评审补漏）**：扫描路径与 resume 消费路径必须走同一 origin 分流规则——`HandoffInbox.ReceiveAsync` 的注入块现将所有信封硬编码赋 `Source = SystemInjection`，须改为按 origin 分支（human → 无 Source 的 user message，机器 → `follow_up`），否则 human 信封在「无人扫描的间歇期到达、下次 resume 消费」时会以系统注入形态进史，恰是本节反对的语义错位。

### 4.3 来源区分

信封新增 `origin` 语义字段（复用 payload 元数据，不改协议），三值：`self` / `system` / `human`。origin 的职责是**消息元数据**（通道选择、审计、desktop 来源展示如 handoff 徽标）：
- **入队排序键 `enqueuedAt`（v0.13 新增，Codex m2）**：信封入队时由 inbox 写入本地时刻（ISO 8601），与派发侧 `dispatchedAt` 分离。**协议地位（v0.18 明确，deepseek m-2）**：Phase 2 新增信封字段——`Handoff` 构造加参、`IsValid` 放宽为可空校验（缺失时排序回落文件 mtime）、`MaxBytes` 预算重算含此字段；不是既有 `CreatedAt` 的别名（发布构造 ≠ 入队时刻，重试信封二者可差数轮）——完成顺序 ≠ 派发顺序；两条消费路径（§4.1 扫描 / resume）统一按它排序，实现跨类型目录的全局 FIFO。
Phase 1 中 chat 只对账不消费（reconcileOnly）。follow-up 扫描**对 chat 主代理不开放**（2026-12-16 拍板）：chat 有用户在场，遗留信封靠对账路径（reconcileOnly）已可覆盖；run 通道是异步委托的主场景，先在 run 上把机制跑通，chat 的开放与否等实弹后有真实体感再议。**chat 允许异步派发（`wait=false`）**（§3.3 澄清）：派发动作经终端审批；完成信封由显式 `run --session` 接收或对账兜底（chat 自身 resume 走 reconcileOnly、仅补签收不注入新信封，§3.5）——「允许派发、不开放扫描」组合见 §3.5 能力矩阵。
- `self`：注入摘要文案——成功「你派出的后台任务完成了」、失败「你派出的后台任务 X 失败了（原因摘要）」；失败是否重派问用户；
- `system`：注入通知（内联全文，见 §4.2）；
- `human`：**origin 推导 ≠ 物化准入**——推导只决定「可能的通道」，物化还需宿主验证（§4.2 信任锚：宿主验证注册表 IPC 命中 + 物化内容 hash 匹配）；未验证或查证失败的 human 走带来源标注的投影注入。origin 与 sender 元数据保留供审计与展示；
- **存量兼容默认推导**：现有同步委托路径发出的完成信封不带 origin——消费侧按 `senderId` 命中**登记表条目**（`taskId`（== invocationId）或 `childSessionId`）推导为 `self`（pi 通道按 `payload.invocationId`（== 登记 taskId）命中登记表——senderId 是 pi 自报 UUID、与 invocationId 不等（代码实证 `CliSubagentDelegationHandler`），childSessionId 又置空，不得按 senderId 反查）；Phase 1 的 handoff 信封（唯一真人转发形态）都是真人消息，缺省推导为 `human`。未知 sender 缺省**按错误代价最小**（§8.5 拍板）：`type=subagent` 不命中登记表 → 保守注入并标注「来源不明的子代理通知」（信息无损，模型 read_file 自查）；`type=handoff` → 维持 human。JSON 反序列化容忍新字段，协议层向前兼容。

**轻推预算归位**：human 物化后模型的响应是正常对话轮，不占 follow-up 轻推预算——`_nudgeCount` 只约束机器类注入（self/system）与 todo 轻推。**计数语义：按 reminder 注入与否计（+1），不按信封数计**——批次含 human 物化不影响计数，纯 human 批次零注入零计数。

### 4.4 chat 场景（元培拍板：先不做）
|---|---|---|---|
Phase 1 中 chat 只对账不消费（reconcileOnly）。follow-up 扫描**对 chat 主代理不开放**（2026-12-16 拍板）：chat 有用户在场，遗留信封靠对账路径（reconcileOnly）已可覆盖；run 通道是异步委托的主场景，先在 run 上把机制跑通，chat 的开放与否等实弹后有真实体感再议。**chat 允许异步派发（`wait=false`）**（§3.3 澄清）：派发动作经终端审批；完成信封由显式 `run --session` 接收或对账兜底（chat 自身 resume 走 reconcileOnly、仅补签收不注入新信封，§3.
| 完成通知 | harness 发事件，模型捡起对话；通知 **inline 最终结果**（v2.1.7，避免父读全量 transcript 浪费上下文） | ❌ 后台完成**不唤醒**调用者（Issue #15723，公认缺口） | Task 终态结果，`job_output` 唯一结果路径 |
### 4.5 异步任务的会话回显（呈现层，元培评审新增）
| 历史写入 | 派发调用 + 通知 | 派发调用 | 派发调用；子会话独立持久化 |
**问题**：同步 delegate 的回显由 ToolResult 自然承载（工具卡片 → 结果块）。异步化后派发即返回、子代理在后台跑，它的运行状态与结果在父会话 UI 上如何呈现？硬约束：**不可能修改父代理的会话历史**——历史是 append-only 权威记录，回显只能是渲染层投影。

**行业模式调研（2026-12-17）**：

| 维度 | Claude Code | Codex | DeepSeek Harness |
|---|---|---|---|
| 异步默认 | 后台默认，需结果才翻前台 | Cloud 任务异步为设计核心 | continuable background subagents |
| 完成通知 | harness 发事件，模型捡起对话；通知 **inline 最终结果**（v2.1.7，避免父读全量 transcript 浪费上下文） | ❌ 后台完成**不唤醒**调用者（Issue #15723，公认缺口） | Task 终态结果，`job_output` 唯一结果路径 |
| 运行中呈现 | 通知事件流 | TUI Ctrl+B 任务列表 / IDE composer 上方面板 | Session panel Subagents 区（activity / token / 时长），外部任务为不可导航叶子 |
| 历史写入 | 派发调用 + 通知 | 派发调用 | 派发调用；子会话独立持久化 |
| 子会话查看 | TaskOutput 读全量（教训） | 打开单独线程 | **打开子会话只读 transcript，不为显示 resume Agent**（显示与执行分离） |
**教训采纳清单**：Claude Code #16789（通知 inline 结果 → 我们的 preview 设计）、#21165（多任务完成只处理第一个 → 整批扫描一次全处理，§4.1）、#78782（通知不对称死锁 → 深度 1 禁止子代理 delegate 已规避）、Codex #15723（后台完成不唤醒 → M-h 唤醒 + 2b 补齐）、DeepSeek continuable 设计（Task/Run/Session 三生命周期分离 → 我们的 taskId / 执行者激活 / childSessionId 分立登记，§5.2 JSON 已同构）。
**采纳的原则**：① 会话历史只记**权威锚点**，运行中状态是面板/事件投影（三家一致）；② 完成通知必须唤醒消费者（Claude Code 的 harness 事件 vs Codex #15723 反面教材——无宿主时就是我们 §3.5 说的「可达但不衔接」边界）；③ 通知 inline 结果摘要而非全量引用；④ 显示与执行分离（读子会话 ≠ resume 它）。
### 4.6 注入 Source 枚举细分（协议变更，元培评审）
**四个时点的呈现设计**：
**问题**：当前 `MessageSource` 二值（null=用户 / `system_injection`=机制注入），todo 轻推与收件箱 follow-up 共用后者——desktop 渲染与审计过滤想区分两种机制只能解析正文文本（脆弱）。元培评审：单值太模糊。
1. **派发时**：`wait=false` 的工具调用**立即返回** dispatched 回执——ToolEnd 在派发瞬间收束，这是派发的天然回显，零新机制。两面文案：模型侧 note（"The task runs in the background. Its completion arrives as an inbox message; keep working."——**model-facing，英文**；预期管理：继续干活别等待。用户侧文案见同段卡片，**user-facing，中文**——v0.18 标注，deepseek n-4）；用户侧 CLI 卡片由 EventRenderer **识别 dispatched 状态渲染友好文案**（「后台任务已派发：〈summary〉，完成后将在收件箱通知」），而非 JSON 预览。卡片含 taskId 供模型后续引用（Claude Code 同款）。
2. **运行中**：进度呈现的锚是 **taskId / childSessionId + 子会话事件流**（评审五轮 Major-1 修正：#34 通道以父 run 的 ToolCallId 为锚——派发 ToolEnd 收束后 CLI `ToolProgressWindow` 即移除条目，晚到事件静默丢弃；M-p 的 detached 执行进程更无通往父 run stdout 的管道，物理不可达）——desktop 活跃任务面板以 **taskId 为键**，数据源为宿主任务注册表（M-h）与子会话事件流 / transcript 尾部（M-p），呈现状态、时长、token（对齐 Cod
3. **完成时（用户可见性）**：完成信封消费产生的 reminder（`Source=follow_up`，§4.6）在 desktop 回放中**不以用户气泡呈现，但渲染为灰色系统行**（「⚙ 后台任务 X 完成」+ 摘要 + artifact 链接，路由数据凭消息元数据 inboxRefs——§4.1 m1 修正；Source 值只选渲染模板）——desktop 侧 system_injection 的过滤是「不当用户气泡」，灰条是它的正规呈现形态（desktop 侧备查方案直接启用）；human 物化消息本来就是正常气泡。**灰条启用即替换 desktop 现有过滤行为**（`ses
4. **查看**：完整结果走 artifact 文件（§3.2 脱敏管线落盘），desktop 从信封引用渲染链接；子会话 transcript 只读打开（DeepSeek 显示/执行分离原则）。
|---|---|---|
**教训采纳清单**：Claude Code #16789（通知 inline 结果 → 我们的 preview 设计）、#21165（多任务完成只处理第一个 → 整批扫描一次全处理，§4.1）、#78782（通知不对称死锁 → 深度 1 禁止子代理 delegate 已规避）、Codex #15723（后台完成不唤醒 → M-h 唤醒 + 2b 补齐）、DeepSeek continuable 设计（Task/Run/Session 三生命周期分离 → 我们的 taskId / 执行者激活 / childSessionId 分立登记，§5.2 JSON 已同构）。
| `follow_up` | 收件箱注入（完成回执摘要 / system 通知 / 未验证 human 投影） | 灰条 + 按 payload origin/正文分文案（⚙ 后台任务 X 完成 / 📩 收到来自 X 的消息 / 🔔 系统通知） |
### 4.6 注入 Source 枚举细分（协议变更，元培评审）

**问题**：当前 `MessageSource` 二值（null=用户 / `system_injection`=机制注入），todo 轻推与收件箱 follow-up 共用后者——desktop 渲染与审计过滤想区分两种机制只能解析正文文本（脆弱）。元培评审：单值太模糊。
- **存量兼容映射（评审六轮修正：双产生者）**：`SystemInjection` 现有**两个**产生者——todo 轻推（`StopDecisionPipeline`）与 resume 收件箱注入块（`HandoffInbox.ReceiveAsync`，Phase 1 已落地，存量 jsonl 已有非 todo 的 `system_injection` 记录）。单字符串无法区分产生者，靠正文嗅探归类是脆弱设计 → 旧值统一映射 **`legacy`**（中性灰条，零机制猜测）；新写入只写 `todo` / `follow_up`。读投影匹配新值集合 + `system_injection`，写投影只写新值；
**提案（机制级粒度，非消息级——单一 `SubAgentCompleted` 覆盖不了全部注入来源：todo 轻推、system 通知、未验证 handoff 投影都不是「SubAgent 完成」）**：
- **消费方联动清单（评审六轮补全，三处）**：
| Source 值 | 机制 | desktop 渲染模板 |
|---|---|---|
| `todo` | todo 停止轻推（`TodoStopPolicy`） | 灰条「继续工作提示」 |
| `follow_up` | 收件箱注入（完成回执摘要 / system 通知 / 未验证 human 投影） | 灰条 + 按 payload origin/正文分文案（⚙ 后台任务 X 完成 / 📩 收到来自 X 的消息 / 🔔 系统通知） |
| `legacy` | 存量 `system_injection`（产生者不可辨，见下） | 中性灰条「系统提示」（不猜机制） |

- **命名原则（元培拍板）**：Source 值 = **机制语义名**，不锚定实现细节——`follow_up` 不带 `inbox` 前缀（信封存在收件箱里是实现巧合，机制本质是「提醒有事要接起来」，将来载体变化值名不失效）；未来新机制按此风格扩展（如 2b 的 `trigger`）；
- **存量兼容映射（评审六轮修正：双产生者）**：`SystemInjection` 现有**两个**产生者——todo 轻推（`StopDecisionPipeline`）与 resume 收件箱注入块（`HandoffInbox.ReceiveAsync`，Phase 1 已落地，存量 jsonl 已有非 todo 的 `system_injection` 记录）。单字符串无法区分产生者，靠正文嗅探归类是脆弱设计 → 旧值统一映射 **`legacy`**（中性灰条，零机制猜测）；新写入只写 `todo` / `follow_up`。读投影匹配新值集合 + `system_injection`，写投影只写新值**且仅新产生注入**——存量行往返原样回写（与下方顺序门 ③ 同口径，v0.17 同步）；
- **渲染责任分层**：Source 定渲染模板，payload origin / 正文定模板参数（与 §4.2「origin 是消息元数据」一致）；
- **消费方联动清单（评审六轮补全，三处）**：
1. core `MessageSource` 枚举 + `MessageConverters` 读写投影扩展（读匹配新值集合 + `system_injection`；写只新值**且仅新产生注入**——存量行往返不迁移，见下方顺序门 ③），往返守恒测试锁全部值双向；
2. **CLI `ChatRenderer`**（回放灰 ◇ 行）——现按原始 `MessageRecord.Source` 精确匹配 `"system_injection"`，须改枚举集合；不改则新值落盘后 CLI 回放把机制文本渲染成用户气泡（2026-11-30 修复回归）；
3. desktop `session-messages.ts` 回放过滤 → 枚举集合判断 + 灰条模板按新值路由（§4.5）。
- **上线顺序门（v0.13 新增，Codex M7）**：新值写入与旧端读取之间存在窗口——桌面回放现只跳过精确 `system_injection`、CLI 渲染同样是精确匹配；核心若先写 `todo` / `follow_up` / `legacy`，旧客户端会把机制文本渲染成用户气泡（伪造用户输入面）。**顺序约束**：① **读取端先行**——core 读投影扩枚举集合（新值 + `system_injection`）、CLI `ChatRenderer`、desktop 过滤三处升级并发布；② **写入切换最后开**——三消费方全部就位后 core 才打开新值写入（**仅新产生的注入写新值**，存量行经读投影往返不迁移——见 ③；v0.14，Codex 复核 M7）；③ **legacy 写投影维持 `system_injection` 原样字节**——存量行经读投影（映射为 legacy 枚举）再写回时**不迁移值**（往返按原值落盘），旧端永远可读，仅新产生的注入写新值；上下文压缩重写旧行同理，重写不改变 Source 值。补测试：「门关闭期零新值行产生」（旧端无新值可误显——旧端精确匹配实现下「旧端读新值不误显」物理不可达，v0.16 与 §9⑦ 门控两侧口径对齐）、「门开启后新版读取端正确识别」、「压缩重写旧行」（往返后旧值原样保留，§9⑦）。

## 5. 孤儿任务生命周期

### 5.1 两个分支

**分支 A：任务完成（主路径，v0.9 重定义）**——执行者（宿主 M-h 或独立执行进程 M-p，§3.2）持有任务至 settled → 脱敏管线 → `NotifyParentAsync` 发完成信封 → follow-up（或下次 resume）消费。父回合退出**不影响**分支 A：执行者独立存活，这是「完成后回信」承诺的承载者。
{ "version": 2, "entries": [
**分支 B：执行者也失联**（宿主退出 / 执行进程被杀）——通知无人发。兜底是**派发登记表对账**：
    "envelopeId": "<派发时预生成；发布经 §5.2.1 专用通知入口强制使用>",
### 5.2 派发登记表（Phase 2 唯一的新存储）
    "dispatchedAt": "...", "summary": "Review the inbox design",
异步任务的**会话回显**（派发/运行中/完成在父会话 UI 上如何呈现，且不修改会话历史）是呈现层设计，见 §4.5。
    "delivery": "pending | published | acked | none",
会话目录新增 `dispatches.json`（原子写。**损坏处置（v0.13 修正，Codex M2）**：fail-loud——对账报告报「登记不可读，N 个已派发承诺状态未知」，要求人工恢复；**不得回落空表**：空表 = 已返回 `dispatched` 的承诺全部蒸发，比崩溃更危险（`SessionTodoStore` 的回落空表语义不适用于登记表）。**并发语义（元培 P1-3）**：登记 / 终态更新 / 清理的全部读改写按会话串行化；**登记锁是独立的短时跨进程文件锁**（会话目录级），不复用 run 会话锁。**锁纪律（v0.15 修正为叶锁规则；v0.14 的绝对「互不嵌套」在主派发路径上不可满足——`AcquireSession` 契约是生命周期锁，run 持会话锁直至退出，而派发登记必须由派发动作在 run 进程内同步完成（§3.1「登记成功落盘后才返回 `dispatched`」），持会话锁期间写登记是构造上必然；pi 验证轮 Major-1）**：登记锁是**叶锁**——① 持登记锁期间不得获取任何其他锁（会话锁 / 信封锁）；② 会话锁持有者可短暂获取登记锁（派发登记、终态回写），登记操作持锁短、用完即放；③ 反向长路径禁止——执行者与对账流不得在持会话锁 / 信封锁时执行登记**复杂读改写**（全表清理、批量迁移）。**批量补登记（v0.18，deepseek m-4）**：一次对账的补登记**攒批**——在**当前会话锁内短提交**（获取登记锁 → 一次性读改写整表 → 释放登记锁，叶锁 ② 语义；一轮对账至多一次全表重写），**不是**退出阶段集中提交（登记应在补齐时点落盘，拖到退出放大丢失窗口）；逐条循环多次持登记锁禁止（v0.19 明确提交时点，Codex 三轮）；**登记表上限（v0.18，deepseek m-5）**：200 条，超限按终态时间 LRU 淘汰已 acked 条目（未 acked 条目不淘汰——派发承诺不蒸发）；**软限语义（v0.19，Codex 三轮）**：满 200 且无可淘汰项时**允许临时超限 + Warning 日志**，不拒绝新派发（拒绝会让 `wait=false` 直接失败，违背「登记成功落盘后才返回 dispatched」的承诺语义）；**单条补写（对账静默补登记）按 ② 的短临界区执行**——run / chat 均持生命周期会话锁进入收件箱处理，禁止单条补写会使矩阵的「静默补登记」无从落地（v0.16 澄清，Codex 签收轮锁路径阻塞）。单向嵌套既有锁下无环、又满足同步登记。信封锁只在 inbox 操作内部获取）：
```
```json
{ "version": 3, "entries": [
{ "taskId": "...", "childSessionId": "...", "adapterKey": "insighta|pi",
"envelopeId": "<派发时预生成；发布经 §5.2.1 专用通知入口强制使用>",
"notifyIntent": "envelope | none",
"dispatchedAt": "...", "summary": "Review the inbox design",
"execution": "running | completed | failed",
"delivery": "pending | published | acked | none",
"resultArtifact": "<执行终态结果引用，先于发布写入>",
"publishIntent": { "endpoint": "...", "type": "...", "envelopeId": "...", "taskId": "...", "lastPublishAttemptAt": "...", "attemptCount": 0,
"businessContentHash": "<Summary/Body/Refs（信封层不可变业务字段）规范化 JSON 摘要，执行者首次发布前冻结>" },
"executorRef": { "kind": "m-h | m-p", "pid": 0, "processCreatedAt": "...", "instanceId": "<宿主连接 id 或执行进程 GUID>" } } ] }
```
| 态 | 判据 |
**示例注记（v0.18，deepseek n-8）**：上方 JSON 中 `"execution": "running | completed | failed"` 的竖线是**枚举占位**（合法值三选一），非字面 JSON 值；`publishIntent` 内的 `attemptCount: 0` 才是字面量示例。**执行与送达双轴（元培 P1-2，v0.13 扩展 / v0.14 补强）**：`execution`（子代理任务结果）与 `notifyState`（完成信封投递状态；**v0.19 由 `delivery` 改名**——与 Phase 1 信封协议字段 `Delivery`（"passive"）彻底同名脱钩，deepseek n-2 / Codex 三轮）分离记录。`notifyState` 四值（`none` / `pending` / `published` / `acked`；**工具回执的 `status=dispatched` 是派发承诺态、不是 `notifyState` 的取值**——v0.18 澄清，deepseek n-9）：`none`——`notify_parent=false` 纯后台任务预期无信封，与「发布失败」（pending 卡住）区分，对账不提示。**单调推进（v0.13，Codex M2）**：`pending → published → acked` 单向，消费者先写 `acked`、发布者后到的 `published` 写入被拒绝（Ack 抢跑保护）；**有效收据允许 `pending → acked` 直达**（v0.14，Code
| `pending` | 发布 intent 已记录、队列无信封 |
**发布链顺序（v0.13 反转，Codex M2）**：执行者 settled 后——脱敏管线 → **`resultArtifact` 落盘 + `execution=completed/failed` 持久化** → 再尝试发布信封（成功后 `notifyState=published`）。**结果先落盘、后通知**：发布失败不再吞噬结果——执行终态与 artifact 已在盘上，对账兜底可读取；执行失败（execution）与交付失败（delivery=pending 无信封）从此正交。登记写失败独立处理：Warning 日志 + 条目留 `running`，交对账兜底（不放进发布 try 块，归因不错位——沿用既有设计）。
| `acked` | `.done` + 收据 confirmed |
**执行者探活与待接管（v0.14 新增，Codex 复核 Major；v0.18 按 deepseek M-3 减法重设计）**：pid 复用（操作系统重新分配进程 id）是真实威胁，不得凭 pid 单活判定。探活判定按执行者类型：**M-h = 三元组**——pid 活跃 且 `processCreatedAt` 匹配 且 `instanceId`（宿主连接 id，宿主注册表同时标识宿主实例与排队任务）命中；**M-p = OS 直查**——`Process.GetProcessById(pid)` 成功且 `StartTime` 匹配 `processCreatedAt`（进程已死 → 异常即失联；pid 被新进程复用时 StartTime 不匹配即失联），不依赖执行者自报字段（判据来源 ≠ 被审来源，deepseek M-3）。**心跳文件移除（v0.18，deepseek M-3）**：v0.16 的 M-p 心跳机制（heartbeat 文件 + 新鲜度阈值 + 「探测未知」行）整体删除——心跳是执行者自己写的，失联时留下的恰是最后自述，可信度存疑；其唯一增量覆盖的「活着但卡死」场景处置（人工确认）与失联处置（是否重派）同属用户拍板，**trade-off 显式**：以 OS 直查的单点权威 + 「活着但卡死被误判存活」的残余风险，换掉一个文件格式、两个超时常量与矩阵一行。**待接管窗口**：登记已写、`executorRef` 尚未被执行者写入（派发后执行进程未确认接管即崩溃）→ 状态归「待接管 / 状态未知」——提示「任务可能未启动，是否重新派发」，**不报中断、不报完成**（该窗口报中断是误报，Codex 复核）。**待接管窗口**：登记已写、`executorRef` 尚未被执行者写入（派发后执行进程未确认接管即崩溃）→ 状态归「待接管 / 状态未知」——提示「任务可能未启动，是否重新派发」，**不报中断、不报完成**（该窗口报中断是误报，Codex 复核）。
| `obs:unreadable` | 证据文件损坏 |
pi 外部通道无 Insighta kernel 子会话：`childSessionId` 置空；**终态证据（v0.13 改造 + v0.14 观察证据定位，Codex M3 复核）**：`agent_settled` 是**观察证据**而非终态判据——现有适配器读到 settled 后还会等待进程退出、检查 abort 与退出码（`CliPiSubagentAdapter`），登记终态以**适配器最终判定**（正常退出且无 abort）确认为准，由执行者在最终判定后写入 `execution` 并落盘 artifact；settled 早于最终判定出现时（进程 settled 后、退出前崩溃）不得预写终态。执行者完全失联、只剩 transcript 时，对账统一提示「发现可读取结果，终态未知」（矩阵与 §5.3 同口径）。pi 任务关联主键统一 `payload.invocationId`（== 登记 taskId；`senderId` 仅兜底证据，不做关联主键）。
`failed` / `unreadable` 不进对账矩阵——发布终态失败与证据损坏是运维恢复态（人工介入），对账报告如实标注状态、不自动处置。同 ID 重试的「确认同一发布」判定：payload hash 一致才算同一发布确认，**全域命中（仅 id 相同）不算本目标送达**。
#### 5.2.1 收据证据接口（v0.13 新增，Codex M1；v0.14 判据深化）
**resume 对账（v0.13 状态迁移矩阵）**：逐条检查登记表，按 执行 × 交付 × 证据 × 执行者存活 四维裁决——
**固定 ID 的专用通知入口**：预分配 `envelopeId` 此前传不到完成通知——`NotifyParentAsync` 每次自生成新 ID、`SendAsync` 仅接收 passive handoff，预分配 ID 物理流不到信封（Codex 代码核实）。`ILocalInbox` 新增 `PublishDispatchedCompletionAsync(endpoint, envelopeId, payload)`：复用 `SendAsync` 的落盘/幂等内核，接受调用方固定 ID（对照 Phase 1 passive handoff 的调用方指定 ID 路径）。
| execution | delivery | 队列/收据证据 | 执行者 | 处置 |
**送达证据查询（六态；v0.16 增接收失败态）**：`GetDeliveryEvidenceAsync(endpoint, type, envelopeId)` 返回**可观察证据**（信封在队 / `.done` / 收据 / `.failed` 标记 / 证据损坏），不返回结论——结论由对账器结合登记表与发布意图解释（v0.14，Codex 复核：查询端不应自行判断发布意图）。**命名归一（v0.18，deepseek M-2）**：六态是观察侧专用集合，实现与文档统一加 `obs:` 前缀（`obs:pending` / `obs:published` / `obs:acked` / `obs:failed` / `obs:recv_failed` / `obs:unreadable`），下表与矩阵沿用前缀写法（v0.18；v0.19 登记轴改名 `notifyState` 后，观察态与登记轴、信封字段三层名称完全分开，「同名不同物」整体消解——deepseek n-2 同步闭）：
| running | pending | 无信封 | 存活（M-h 注册表 / M-p pid 探测） | **不打扰**（任务进行中；v0.13 修复：不再误报中断） |
| 态 | 判据 |
|---|---|
| `obs:pending` | 队列无信封、无收据、无终态标记——是否构成 pending 由调用方结合登记 intent 解释（收件箱侧无可观察 intent 载体：收据仅含 `{Version, EnvelopeId, Endpoint, MessageId, Received}`；查询端不自行判断发布意图，与「返回可观察证据」原则一致，v0.15 修正，pi 验证轮 Minor-2） |
| `obs:published` | 队列中有该 envelopeId 信封 |
| `obs:acked` | **收据 confirmed 即成立**（`.done` 改名是清理动作、非判据——v0.14 修复「收据已写、`.claim`→`.done` 改名前崩溃」的漏判窗口，Codex 复核 M1） |
| `obs:failed` | 发布终态失败标记（无对应信封落盘） |
| `obs:recv_failed` | 接收侧拒绝落盘的 `.failed` 标记存在（信封曾发布、送达失败；v0.16 显式化） |
| `obs:unreadable` | 证据文件损坏 |
**同 ID 重试的「确认同一发布」判定（v0.14 深化，Codex 复核 Major）**：仅比较 payload 不够——`Summary`/`Body`/`Refs` 三元组相等仍可能是两次内容巧合相同的独立发布。**发布意图快照**（`businessContentHash`——对完成信封 payload 关键字段做 SHA-256，v0.15 更名）：执行者**首次发布前**冻结并随登记落盘（v0.16 修正时点——完成信封内容在执行结束后才产生，派发时无可冻结之物，Codex 签收轮）；对账时优先按快照匹配（`businessContentHash` + endpoint + type + envelopeId 四元组）；快照写失败 → 重试判定显式降级为纯四元组匹配，对账报告标注「无快照」；**无快照的命中 = 内容未经确认，不自动推进 `notifyState`**——四元组相同、摘要不同的候选会被误确认，降级分支只报告「命中但无快照，请人工确认」，签收由用户侧驱动（v0.17，Codex 二轮签收；v0.19 notifyState 改名同步）。
**矩阵匹配顺序**：按行序自上而下、首行命中即裁决——第 9 行（failed 专项）是第 5 行中 failed 部分的提示文案细化，不冲突。**登记更新失败隔离**与**坏收据隔离**维持既有设计：登记写失败独立处理（不进发布 try 块）；对账在 `ReceiveAsync` 之前独立执行，不被 malformed receipt 阻断（Phase 1 fail-loud 维持）。原「终态判定两级信号」的启发式（末行 assistant + 无悬空 tool_call）降级为矩阵「pi settled 证据」列的兜底输入。
### 5.3 语义边界

- 遗留通知**跟着会话走**：在哪个会话派的活，哪个会话负责问。新会话不背旧会话的账。
**resume 对账矩阵（v0.13 建立 / v0.14 归一化重构）**：按 送达观察态（归一化后）× 执行状态（含执行者探活）裁决——
- 分离后独立完成的 pi 任务**可以救回**：pi 进程独立存活写完子会话文件，对账时发现终态 → 读取汇报。这是登记对账方案优于「纯放弃」的关键收益。
| execution | 送达观察态（obs:*） | 执行者 | 处置 |
|---|---|---|---|
| running | 无信封、无收据 | 存活（M-h 三元组全命中；M-p 三元组全命中 **且心跳新鲜**——心跳仅 M-p 定义） | **不打扰**（任务进行中） |
| running | 无信封、无收据 | 探测未知（身份字段匹配但心跳过期 / 缺失，**仅 M-p**；pid 复用即 processCreatedAt 不匹配 → 不在此行，走下方失联行） | **人工确认**（进程可能卡死——不报中断、不报完成，与 §5.2 心跳规则同口径；v0.17 判据互斥化，Codex 二轮签收） |
| running | 无信封、无收据 | 待接管（executorRef 缺失） | 「任务可能未启动，是否重新派发」（v0.14） |
| running | 无信封、无收据 | 失联 + pi settled 证据 | 「疑似完成待读取」（观察证据，终态以最终判定为准） |
| running | 无信封、无收据 | 失联 + 无终态证据 | 中断：「是否重派」（决策权在用户，不自动续跑） |
| running | 有 envelopeId 信封 | — | 「已完成，通知待处理」（正常排队） |
| running | obs:acked 观察态（登记写失败是合法状态，条目留 running） | — | 静默补登记，不提示（v0.15，pi 验证轮 Minor-4） |
| completed | obs:pending 观察态（无信封无收据） | 发布者失联 **或** 发布尝试超窗（lastPublishAttemptAt 超过 2× 重试窗口）**或** 尚未发布（attemptCount=0，时间戳任意——先写 `lastPublishAttemptAt` 后崩溃的窗口同样命中，v0.18 修正，deepseek m-3） | 发布失败残留：「是否读取结果」；尚未发布变体提示「任务完成但未发布（发布前崩溃），是否发布结果」（artifact 引用在登记；失联优先裁决，消除与近活跃行的重叠，v0.17，Codex 二轮签收） |
| completed | obs:pending 观察态（无信封无收据） | 发布近活跃（`lastPublishAttemptAt` 在 2× 重试窗口内，**且未命中上一行**；**失联裁决不看 `lastPublishAttemptAt`**——发布者已失联时窗口值是崩溃前残迹，不得用作「进行中」判据，v0.18 显式化，deepseek M-4） | **发布进行中，不打扰**——宿主常驻存活 ≠ 单次发布仍在进行（M-h 下单次发布失败宿主仍活，存活判据会永久静默），以任务级发布进度为准；v0.16，Codex 签收轮新问题 |
| completed | obs:published 观察态（信封在队列） | — | 正常排队，提示接起 |
| completed | obs:acked 观察态（收据 confirmed、登记滞后） | — | 静默补登记，不重复提示（v0.14） |
| failed | obs:pending 观察态（无信封无收据） | — | 失败残留：「是否重派」（评审四轮补漏） |
| failed | obs:published 观察态（信封在队列） | — | 「任务失败但通知已排队」，提示接起后按失败处理 |
| failed | obs:acked 观察态（失败通知已消费） | — | 静默补登记，不提示（失败通知已读、重提示无意义；v0.16，Codex 签收轮新问题） |
| 任意 | obs:recv_failed 观察态（接收侧拒绝落盘） | — | 「通知送达失败」：报告 + 问是否重发。**与行序裁决的关系（v0.18 修正，deepseek M-2）**：recv_failed 是独立观察态列值，与 published 排队行的观察态**互斥**——「优先于」旧表述指「不被排队行抢先」（v0.16b，pi 验证轮 B），在「首行命中即裁决」下行序天然成立，删去歧义措辞。**重发状态转换（v0.18 重设计，deepseek m-1 硬伤：v0.17 的 `{原id}-r{n}` 派生 id 违反 26 位 ULID 约束——`UlidLength=26` 且接收侧按文件名前 26 字符截断会截回原 id，幂等去重命中旧记录，重发静默失效）**：用户确认重发 → **新 ULID 信封 + payload `resendOf` 指回原 id** 重新入队（26 位合法空间，`IsValid` 无需放宽），原 `.failed` 信封移 `.done` 归档保留失败记录——幂等逻辑对新 ID 天然放行（原 ID `.failed` 直接返回的现状不变），审计链经 `resendOf` 完整可溯。**簿记（v0.17b，pi 复核 N3）**：重发时登记条目 `envelopeId` / `publishIntent.envelopeId` **同步更新为新 ID**（否则原 ID 归档后六态查询落 obs:pending 观察态 → 三合一行重复打扰、诱导二次重发）；`businessContentHash` 快照沿用（内容未变）；**重发上限**：`resendOf` 链深 ≤3（防无限重发，v0.18，deepseek n-5），超限只报告不提供重发选项；重发信封收据独立记录 |
1. ~~chat 主代理是否开放 follow-up 扫描~~ 已拍板：先不做（§4.4）。
**接收侧失败区分（v0.14，Codex 复核 Major）**：接收侧拒绝落盘的 `.failed`（`HandoffInbox` 接收入口）意味着信封**曾发布**——观察态为独立 `recv_failed`（矩阵专属行处置——若归并 published，会被排队行抢先命中，v0.16b，pi 验证轮 B）、提示「通知送达失败」，**不得报成「从未送达」**；发布侧终态失败（无对应信封落盘）才是「发布失败残留」。两者证据来源不同（接收侧标记 vs 发布意图无对应信封），矩阵按观察态自然区分。
3. ~~后台并发闸门上限~~ 已拍板：沿用 4（2026-12-16，§3.2）。
`failed` / `unreadable` 证据态不进矩阵裁决——发布终态失败与证据损坏是运维恢复态（人工介入），对账报告如实标注状态、不自动处置。
5. ~~未知 sender 缺省推导原则~~ 已拍板（2026-12-17）：**按错误代价最小选默认**——`type=subagent` 且不命中登记表 → 保守注入并标注「来源不明的子代理通知」（信息无损，模型 read_file 自查）；`type=handoff` 不命中 → 维持 human（Phase 1 兼容）。
**矩阵匹配顺序**：按行序自上而下、首行命中即裁决（v0.14 重构后 completed / failed 已拆行，无吞行）。
7. ~~重复物化的幂等锚点~~ 已拍板（2026-12-17）：**来源标注内嵌信封 id**——`[xxx 的微信消息 · <id>]`，兼作幂等锚与对账锚（resume 对账可顺带回答「这条处理过没有」）。
**登记更新失败隔离**与**坏收据隔离**维持既有设计：登记写失败独立处理（不进发布 try 块）；对账在 `ReceiveAsync` 之前独立执行，不被 malformed receipt 阻断（Phase 1 fail-loud 维持）。
### 5.3 语义边界
10. ~~`humanVerified` 的宿主确认机制~~ 已拍板（2026-12-17）：**desktop IPC 宿主为可信输入面**——宿主发起的 handoff 发送时标记 `humanVerified`（用户亲自操作 = 可信），`session_send` 模型转发与存量信封不标记 → 走投影注入，desktop 标记上线后自然升级物化。**v0.13 强化（Codex M6）**：标记升级为可持久化核查的证据链（验证记录 + 身份绑定 + 缺证据降级投影），见 §4.2。
- 遗留通知**跟着会话走**：在哪个会话派的活，哪个会话负责问。新会话不背旧会话的账。
- 真孤儿（子进程也被杀）：子会话无终态 → 对账报告「中断」→ 用户决定重派。静默丢失的任务在登记表里仍可见，不静默。
- 分离后独立完成的 pi 任务**可以救回**：pi 进程独立存活写完子会话文件，对账时发现终态 → 读取汇报。这是登记对账方案优于「纯放弃」的关键收益。**口径统一（v0.14，Codex 复核 M3）**：transcript 可读但无适配器最终判定时，对账提示统一为「发现可读取结果，终态未知」（与 §5.2 矩阵同口径），不猜终态。

## 6. 路线：2b / 2c（本文不实现）

- **2b wake 唤醒**：信封 `Delivery=wake` → 发布方 spawn 目标会话 run。前置拍板：无人值守授权姿态（FullAccess/profile/IPC 宿主三选）、速率上限（建议 10 分钟 ≥6 次，超限降级 passive）、执行主体（发布方进程 or desktop 宿主）。
- **2c desktop 宿主 + Codex 子代理**：desktop 作为常驻收件箱扫描者与唤醒执行者；Codex 以外部子代理定义接入（对齐 pi 的宿主契约模式，需调研 codex 非交互模式的稳定输出协议）。终局：Insighta 发起 → Codex 领任务 → 完成信封 → desktop 衔接 → Insighta 自然接上。
- 本文的协议层（信封、origin、登记表、follow-up）对 2b/2c 直接复用，无返工面。

## 7. 明确不做

- 不做跨会话收件箱合并视图（会话边界是特性）。
- 不做任务优先级/抢占（排队即 FIFO，租期外靠对账）。
- 不做后台任务中途控制（steer/cancel——cancel 可后续加，steer 明确不做，同 pi 侧拍板）。
- 不做 idle 主动唤醒（2b 范围）。
- 不改变同步 delegate 的任何行为（默认 `wait=true`）。

## 8. 开放问题（需拍板）

1. ~~chat 主代理是否开放 follow-up 扫描~~ 已拍板：先不做（§4.4）。
2. ~~follow-up 注入摘要 vs 全文~~ 已消解（§4.2 分流拍板：human 全文直进历史、self/system 注入，无需二选一）。
3. ~~后台并发闸门上限~~ 已拍板：沿用 4（2026-12-16，§3.2）。
4. ~~登记 `dispatches.json` 的保留策略~~ 已定（评审 M3 联动）：终态条目**必须保留**（发布失败后的唯一恢复通道），滚动清理仅清已通知确认的旧条目，保留近 10 条防膨胀。
5. ~~未知 sender 缺省推导原则~~ 已拍板（2026-12-17）：**按错误代价最小选默认**——`type=subagent` 且不命中登记表 → 保守注入并标注「来源不明的子代理通知」（信息无损，模型 read_file 自查）；`type=handoff` 不命中 → 维持 human（Phase 1 兼容）。
6. ~~混合批次的 reminder 位置~~ 已拍板（2026-12-17）：**置尾**——物化按 FIFO 逐条就位在前，合并 reminder 收尾作「本批次工作清单」，列出全部待处理项（机器项带摘要行，human 项带一行指引「已入史见上文，待回复」）。
7. ~~重复物化的幂等锚点~~ 已拍板（2026-12-17）：**来源标注内嵌信封 id**——`[xxx 的微信消息 · <id>]`，兼作幂等锚与对账锚（resume 对账可顺带回答「这条处理过没有」）。
8. ~~后台任务持有者模型的实施顺序~~ 已拍板（2026-12-17）：**M-h desktop 宿主持有优先**（常驻宿主天然管理生命周期，2c 终局前置），M-p detached 执行进程为 run 直跑兜底（desktop 已有 channel-watch / bridge 基础）。
9. ~~默认 run 的 follow-up 扫描装配~~ 已拍板（2026-12-17）：**follow-up 强制开启**——派发能力与扫描装配绑定（能力原子性：能派发就必能接住完成信封），`enable_stop_check` 只控制 todo 轻推，不再约束收件箱扫描。**v0.14 限定（Codex 复核 Minor；v0.15 补点名）**：总则限定为**支持异步的主 run**（§3.5 矩阵 M-h / M-p 行，run FullAccess Hard 档行同属强制装配范围）——chat 允许派发但无扫描（§4.4），交付由显式 `run --session` 承接（§3.5），不违背能力原子性；chat FullAccess 无终端审批钩子（`ChatApplication` FullAccess 分支），派发行为与 Default 一致（§3.5 执行者归属）。
10. ~~`humanVerified` 的宿主确认机制~~ 已拍板（2026-12-17）：**desktop IPC 宿主为可信输入面**——宿主发起的 handoff 发送时标记 `humanVerified`（用户亲自操作 = 可信），`session_send` 模型转发与存量信封不标记 → 走投影注入，desktop 标记上线后自然升级物化。**v0.14 重设计（Codex 复核 M6 not-resolved；v0.15 同步术语）**：payload 标记降级为发送方声明，判据 = 宿主验证注册表（IPC 实时查询 + 物化内容 hash 绑定），见 §4.2。
**AutoGen 分层印证**：消息（模型可见）与事件（宿主消费）分离是我们既有决策（#34 过程文本不进会话历史、SystemInjection 落盘与 LLM 投影分离）的业界同构，坚持不变。
## 9. 测试与验收
---
- **① 契约**：`wait=false` 立即返回（ToolResult 不含子代理结果），且**登记成功落盘后才返回**（登记写失败 → 该路同步错误）；后台完成产生通知信封（payload 含脱敏 preview + artifact 引用，独立 per taskId）；同步路径行为零变化（现有 SubagentToolTests 全绿即证）。
- **② 执行者（元培 P1-1 验收必测）**：「父回合先结束、子任务后完成」→ 完成信封照常落盘 → resume/follow-up 可读（M-h 与 M-p 各一）；父回合正常 `run.completed` 后派发的第二个任务仍能完成回信。
- **③ 运行中提交协议（元培 P1-4，v0.13 五步版）**：注入消息历史落盘一次 + 当前上下文同消息（无双写）；**半批不可能**——提交中断整批不落盘，重放零重复零丢失（Codex M4）；「历史已写、部分签收」崩溃 → 重放按 manifest/收据幂等补签收（三级判据，§4.1）；**两处中断 + resume 入口（v0.19，Codex 三轮阻塞）**——「manifest pending、历史未写」与「历史 fsync 完成、confirmed 未置」两处中断，以及过期 claim 经普通 resume 触达 pending 批次信封 → manifest 裁决生效（不分配新 id、按态处置）；机器摘要类超预算整封留队不注入（不截断），system 通知类走索引出口（§4.1，M5）；**认领前三边界**——MaxRounds 收尾 / 空文本止损 / 预算耗尽先于认领退出；**租期回收**——无主 claim 过期回收、有效锁持有者不回收。
- **④ follow-up**：模型停止 + 收件箱有信封 → 注入一次 → 处理 → 再停放行（复用 StopDecisionPipeline 测试骨架）；空收件箱零注入；MaxRounds 收尾不注入；**todo 轻推与收件箱同 turn 双触发 → 合并为一条提醒**；**派发后立即停止 → 必须放行**（running 不阻塞停止不变量）；**human 信封物化** → user message 入史（原文完整 + `[来源]` 标注、无 Source 标记）→ 信封摘除 + 收据 → 模型正常响应且不占轻推预算；**system 通知注入** → 内联全文（短通知）；**机器信封注入即摘除** → 队列清空、下一 turn 停止零重复注入（reminder 入史可回查）；**FIFO 顺序** → 多信封按到达序注入/物化；**origin 缺省推导** → self 锚登记
- **⑤ kill 交错（正序语义，envelopeId 证据链；v0.13 随发布链反转更新）**：kill 于「信封发布前」→ 终态与 artifact **已落盘**（先持久化后发布）+ `notifyState=pending` + 队列无信封 → 对账报「已完成未送达，是否读取结果」（不再依赖进程存活猜测）；kill 于「信封发布后」→ 队列有 envelopeId 信封 → 报「已完成，通知待处理」；`delivery=acked` → 对账静默（已送达）；固定 ID 由专用通知入口保证（§5.2.1），同 ID 重试以发布意图四元组 + 规范化摘要判「确认同一发布」（v0.15 同步，pi 验证轮 Nit-1）。
- **⑥ 并发登记（元培 P1-3，v0.13 补强）**：两任务并发派发/同时终态更新 → 串行化后两份承诺都不丢（互相覆盖即失败）；`notifyState`/`execution` 双轴状态迁移矩阵断言；**Ack 抢跑**——消费者先 acked、发布者后到的 published 写入被拒（单调推进，Codex M2）；**登记锁独立且为叶锁**——持登记锁期间不获取任何其他锁；会话锁持有者可短暂获取登记锁，反向**长路径**禁止（§5.2 锁纪律叶锁规则，v0.15/16），不复用 run 会话锁。
- **⑦ 对账**：登记表 + 半途子会话 → resume 报告中断；**执行者仍存活** → 不报中断（running/pending + 存活证据，v0.13 M2 修复误报）；pi 独立完成 → resume 可读结果（终态证据 fixture 用**实际部署版本**的原生会话锁定——stdout 事件流不能证明 JSONL 落盘，Codex M3）；执行者失联只剩 transcript → 「发现可读取结果，终态未知」降级提示；损坏 `dispatches.json` **fail-loud**——对账报「N 个承诺状态未知」，不再回落空表（v0.13 M2 反转）；**human 双条件** → 未验证 human 走投影注入（不物化）、宿主验证注册表命中且物化内容 hash 匹配才物化（元培 P1-5 + Codex 复核 M6：**payload 标记不作判据**——注册表无
- **⑧ 呈现层（§4.5）**：dispatched 卡片友好文案（EventRenderer 识别 + 非 JSON 预览）；灰条呈现（desktop 回放由过滤替换为灰条）；实时事件同 MessageId（human 物化实时事件 + 回放 sourceId 判重幂等）；CLI 晚到 progress 事件静默丢弃不异常。
- **⑨ 实弹**：IPC run 双任务——wait=false 派发 pi → 主代理继续干第二件事 → pi 完成信封落盘 → resume/follow-up 消费 → 结果可读。
- **⑩ v0.14 阻塞验收（Codex 首轮 + 处置复核两轮，合入前必过项）**：① 发布失败——终态 + artifact 已落盘 → 提示读取结果；**区分「发布者仍在发布」与「确已失败」**，覆盖「发布成功、登记仍 pending」组合（v0.14）；② Ack 抢跑——迟到 published 写入被拒；**有效收据允许 pending→acked 直达**；覆盖「收据已确认、`.done` 未改名」崩溃窗口（v0.14）；③ 执行者存活——M-h 三元组全命中 / M-p OS 直查命中（pid 活跃 + StartTime 匹配）→ 零误报中断；补 **pid 复用**（OS 直查 StartTime 不匹配 → 失联）、**待接管**（executorRef 缺失 → 「可能未启动」）两样本（「探测未知」样本随心跳机制移除；验收同步 v0.19，Codex 三轮）；④ 半批提交——提交中断整批不落盘，重放零重复零丢失；补「已提交 → 半签收 → **压缩** → 重启」组合——batch manifest 幂等判据生效、零重复注入（v0.14）；⑤ 合法超限队首——索引行注入 + 全文可读 + 队列不滞留；补**未验证 human 长正文**（投影超限同样外置）与**签收后跨重启回查**（收据路径可读，v0.14）；⑥ 真人标记无证明——**字段齐全但注册表无记录**、**注册表命中但物化内容 hash 不符**两负例 → 投影注入（v0.14 信任锚重设计）；⑦ Source 上线门——**门关闭期零新值行产生**（旧端精确匹配实现下「旧端读新值安全」物理不可达，验收条件改为门控两侧）+ **门开启后新版读取端正确识别**；压缩重写旧行 Source 值原样保留（v0.14 改写，Codex 复核 not-resolved → 修复）；⑧ 受限宿主——夹具同时放 queued 新信封与待补签收 claim：--profile reconcileOnly **补签收保留**（对账修复非消费）但**零新消费**（不注入、不移出非收据项）；内部子代理零接触（v0.14 明确语义）；⑨ FIFO——跨类型批次、派发序与完成序相反 → 两消费路径同序；补**存量 v1 信封混排**（enqueuedAt 可空 → mtime 回退键，v0.19 统一，Codex 三轮）与**同刻并列**（envelopeId 字典序兜底）样本（v0.14）；⑩ origin 缺省推导——pi 样本必须用**会话 UUID ≠ invocationId**（senderId 反查必不命中，验证 payload.invocationId 主键，v0.14）。
- **⑪ 重发中断恢复（v0.19，Codex 三轮新问题）**：「新信封已入队、登记尚未切换」中断 → resume 按 `resendTarget` 识别收尾（归档旧信封 + 切换登记、清除标记）、**不提示重发、不产生第二个新 ULID**；「新信封未入队、标记已在」中断 → 用标记内已分配 ID 重新入队；`resendOf` 链深 ≤3 上限在恢复路径同样生效。

## 附录 A：业界对照（2026-12-18 explorer 调研，八家）
核心设计决策的先例支撑（详细调研记录见 explorer 会话产物）。**处置说明（v0.18，deepseek n-10；v0.19 判定语义钉死，Codex 三轮）**：判定列 ✅ = **采纳**——正文落地位置见首列章节引用；本表无 ❌ 行（八家对照无否决项），「超出业界的部分」为有意加做的工程冗余：
| 我们的决策 | 业界先例 | 判定 |
|---|---|---|
| 停止时扫描 + 完成信封（§4.1） | Claude Code completion notification 后续 turn 回主代理（官方文档 sub-agents）；Codex #15723 不唤醒是公认 bug，社区修复（watcher 认领 + atomic claim + synthetic function_call_output）与我们同构 | ✅ 正例 + 反面教材双印证 |
| Source 机制枚举（§4.6 todo/follow_up/legacy） | Claude Code 后台报告标 automated event、subagent 报告 header 声明「无用户权威」；AutoGen `source: str` + 消息（BaseChatMessage）/事件（BaseAgentEvent）双类分层；LangGraph `additional_kwargs.notification` 结构化标记 | ✅ 三家同构；封闭枚举比 AutoGen 开放字符串更严格 |
| 不自动重放、拿出来问（§5.2 对账） | CrewAI checkpoint「不重跑已完成 task」按完成事件对账；LangGraph 节点重放但官方警告副作用幂等前置（我们工具调用不天然幂等 → 印证不重放拍板）；Goose「持久化 ≠ exactly-once 副作用，需业务侧幂等」；AutoGen save/load state + 宿主重新驱动 | ✅ 四家共识：持久化凭据 + 显式继续 |
| humanVerified 信任门（§4.2） | Claude Code subagent 报告 header：报告内指令只是 subagent 的话、没有用户权威；后台报告为 automated event 非用户消息 | ✅ 同构，我们更严 |
| 面板呈现（§4.5） | Claude Code subagent 面板 + `/tasks` + Agent view（Needs input/Working/Completed 分组）；Codex Cloud/App 任务面板；OpenHands 侧栏嵌套子会话树 | ✅ 主流共识 |

**超出业界的部分（工程冗余而非方向偏离）**：三方证据链对账（envelopeId + 队列 + 收据审计，Codex atomic claim 是雏形）、运行中提交协议五步、`legacy` 中性值（Claude Code 用 header 注释方式，我们是枚举值）。

**业界警示（LangGraph）**：节点重放要求副作用幂等前置——我们「不自动重放」的拍板恰好避开了这个坑；未来若引入任何重放机制，须先解决工具调用幂等。

**AutoGen 分层印证**：消息（模型可见）与事件（宿主消费）分离是我们既有决策（#34 过程文本不进会话历史、SystemInjection 落盘与 LLM 投影分离）的业界同构，坚持不变。

---

*由 Insighta 起草于 2026-12-16，评审流程：pi-coder 六轮 → 元培人工评审四轮 → explorer 业界对照*


*由 Insighta 起草于 2026-12-16，评审流程：pi-coder 六轮 → 元培人工评审四轮 → explorer 业界对照*
