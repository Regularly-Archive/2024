# InsightaAI Inbox 消息总线设计 · 独立交叉评审 R3

**评审结论：有条件通过，暂不建议按当前文本直接施工。**

共发现 **12 项 Major、9 项 Minor、5 项 Nit**。其中多项来自前两轮修订之间的组合效应，以及设计文档与实际代码之间的差异。

| 评审信息 | 基线 |
|---|---|
| 评审日期 | 2026-12-15 |
| 设计文档 | [inbox-message-bus-design.md](./inbox-message-bus-design.md)，v1 定稿，文档提交 `b51af70` |
| 主库 | `research/desktop-ui`，`6ceeab7` |
| Desktop 仓 | 相邻目录 `../InsightaAI.Agent.Desktop/`，`7469d5d`。下文 Desktop 源码链接按此目录布局解析 |
| 范围与假设 | 静态评审，交叉核对两仓源码与 Windows、Node.js、.NET 文件操作契约。假设本机 NTFS、常规大小写不敏感目录、两端共享同一用户目录，同目录 rename 具有设计假定的原子可见性。竞态由操作时序推演，未进行文件系统实弹测试 |

**不挑战 §11 的 13 条已拍板决策。** 本轮关注实现这些决策所需的协议约束。下文行号对应上述版本，建议修订均为片段级提案。

## 一、Major

### R3-M01 · §3.2 / §3.7 / §10　Node 的 `wx` 哨兵与 pending 协议直接冲突

**P0 阻塞**

前轮 M2 识别了 Node rename 覆盖目标的问题，但引入了一个更直接的发布竞态。

| 时序 | Desktop 写方 | CLI 消费方 |
|---|---|---|
| T1 | 写完合法 tmp | |
| T2 | `openSync(final, 'wx')` 创建空文件 | |
| T3 | | 扫到合法名称的零字节 pending |
| T4 | | 解析失败，转 `.dead` |
| T5 | rename tmp → final | |

最终同一 id 同时存在 `.dead` 和 pending。若写方在 T2 后崩溃，合法消息甚至没有机会完成发布，后续重发还会被幂等检查拦截。

Node 官方文档明确说明 [`wx` 会创建文件](https://nodejs.org/docs/latest-v22.x/api/fs.html#file-system-flags)，[`rename` 会覆盖已有目标](https://nodejs.org/docs/latest-v22.x/api/fs.html#fsrenameoldpath-newpath-callback)。这两个操作的组合无法提供协议要求的单步可见性。

**建议修订**

原文（L249）

> desktop 侧用 `fs.openSync(final, 'wx')` 哨兵预占（§3.2 Node 语义分叉）。

→ 建议替换

> 任何写方不得以 pending 最终文件名创建占位文件。排他协调项必须使用扫描器明确忽略的独立名称。完整信封仅在发布操作成功时首次以 pending 名称可见。Node 与 .NET 须共同遵守同一发布互斥协议，并定义协调项的崩溃释放机制。

**修订理由**　`{id}.json` 已经是协议规定的唯一入队形态，不能同时承担“尚未入队”的占位语义。§3.2 及 §10 P0 对哨兵的要求须同步修订。

### R3-M02 · §3.7 / §4.1 / §7.2　全状态族预检仍然无法保证幂等

**P0 阻塞**

即使解决 M01，前轮 M1 的全状态族预检仍存在检查与提交之间的竞态。

| 时序 | 写方 A | 写方 B | 消费者 |
|---|---|---|---|
| T1 | 检查全状态，空 | | |
| T2 | | 检查全状态，空 | |
| T3 | 发布 pending | | |
| T4 | | | pending → claim |
| T5 | | 无覆盖发布成功 | |

两个写方都遵守了 §3.7，仍然产生一份 claim 和一份 pending。

另一个遗漏是幂等作用域。`id` 声明为全局唯一，但状态族查找天然局限于 `{endpoint}/{type}/`。同 id 跨 type、跨 endpoint 重发时，当前协议没有定义结果。

**建议修订**

原文（L245）

> 同 id 的任意状态文件……任一存在即视为已发送。

→ 建议替换

> v1 明确幂等键的作用域。对同一幂等键，发布方须在跨进程互斥保护下完成全状态族复查与发布，并与可能改变该检查结果的状态迁移协调。重复发送不得产生第二份可消费实例。明确该保证持续至幂等记录被 GC 清理为止。

**修订理由**　单步无覆盖移动只能保护某一个目标文件名。当前协议在多个文件名之间迁移，需要覆盖整个消息生命周期的幂等约束。

建议 P0 增加“两个写方并发重发，第三方在两次发布之间 claim”的测试。现有五状态顺序测试无法覆盖这一反例。

### R3-M03 · §3.1 / §3.4 / §4.1　文件名、目录与信封身份缺少强绑定

**P0 阻塞**

目前只有 `to.endpoint` 与目录一致性被明确要求。以下情况没有对应裁决。表中 A、B 代表不同的合法 ULID。

| 磁盘事实 | 信封声明 | 风险 |
|---|---|---|
| `handoff/A.json` | `id=B` | 幂等键、审计、replyTo 分裂 |
| `handoff/A.json` | `type=followup` | 可能错误享受恒 allow |
| `im/A.json` | `type=handoff` | 可能绕过目录对应的 IM 纪律 |
| `subagent/A.json` | `payloadType=handoff.v1` | 使用错误的载荷解释器 |
| 同一 ULID 的大小写变体 | 字符串比较不同 | 文件系统与内存判重结果不一致 |

尤其是 §5.2 的 IM union 判据只覆盖信封内两个字段，尚未覆盖作为路由事实源的目录 type。

Windows 默认不应假设文件名大小写敏感，微软对此有[明确说明](https://learn.microsoft.com/en-us/windows/win32/fileio/naming-a-file)。

**建议修订**

原文（L143–147，字段约束摘录）

> `id` — ULID，全局唯一，幂等键
>
> `type` — 字符串；未知 type 按 §5.2 保守默认处理（不毒丸）

→ 建议替换

> 持久化身份由目录 endpoint、目录 type、文件名 id 三元组确定。信封对应字段必须与三者逐一匹配。id 采用规范大写 ULID，session endpoint 采用小写 12 位十六进制，type 采用规范小写。id/type 不一致转 dead(schema_invalid)，endpoint 不一致沿用 failed(target_mismatch)。已注册 type 的 payloadType 与 payloadVersion 必须满足注册表约束。

**修订理由**　准入、路由、幂等、失败处置和审计必须指向同一条消息，避免不同消费者选择不同字段作为权威依据。

### R3-M04 · §4.2 / §4.3 / §9　回滚改写能够复活已经失去的 claim

**P0 阻塞**

当前 `_attempts` 回滚需要先改写 claim，再将其恢复为 pending。假设消费者 A 在改写过程中暂停。

1. A 持有 `X.json.claim-cli-t1`。
2. A 写好包含 `_attempts=1` 的 tmp。
3. A 暂停超过租期。
4. B 回收旧 claim，再次认领为 `X.json.claim-desktop-t2`。
5. A 恢复，将 tmp rename 到旧 claim 名称。
6. A 将重新出现的旧 claim 回滚为 pending。

此时已有一份合法的新 claim，又产生了一份 pending。

§4.2 所依据的“旧 claim 消失即失去处置权”在第五步失效。因为这一步 rename 的源是 tmp，旧 claim 只是目标名，旧 claim 消失不会导致 ENOENT。

该问题超出了文档已经接受的租约重复执行窗口，单纯文件操作就能破坏独占性。

**建议修订**

原文（L282）

> 回滚 = 信封改写追加 `_attempts` 注记（`{"_attempts": n}`，claim 独占态下 tmp+rename 原子改写）→ `rename(claim → {id}.json)`。

→ 建议替换

> claim 使用唯一认领令牌，时间戳仅承担租期计算。所有可能重建 claim 名称的操作必须与回收、删除共享互斥保护，并在保护范围内核验当前认领令牌。已失去处置权者不得创建、覆盖或恢复旧 claim。亦可将尝试次数纳入状态名称，使回滚仅依赖以当前 claim 为源的单步迁移。

**修订理由**　租约系统必须防止旧持有者在失去租约后重新获得写入能力。单靠 `consumer + epoch 毫秒` 也不足以承诺认领代次唯一。

Held 的批准、拒绝回调同样需要绑定认领令牌，避免过期 UI 操作作用于新一轮认领。

### R3-M05 · §4.2 / §8.2 / §8.4　done 确认时机早于消息真正进入目标会话

**P0 阻塞**

当前的两条确认路径都会出现不可恢复的消息丢失。

- [RunApplication.cs:303–319](../../src/InsightaAI.Agent.Cli/Apps/Run/RunApplication.cs#L303) 发出 `run.started`，随后再次获取 LLM 历史并进入 `RunStreamAsync`。
- [Agent.cs:722–748](../../src/InsightaAI.Agent/Agent.cs#L722) 设置持久化回调，追加本轮输入，完成后才发出 `AgentUserPromptEvent`。

Desktop 观察到 `run.started`，立刻将消息改为 done，此时进程被杀或本轮消息写盘失败。CLI 也可能完成注入文本组装，将消息改为 done，但在 `AddMessageAsync` 前崩溃。

两种情况都会产生终态审计记录，目标历史却没有对应内容。租期回收也无从恢复。

**建议修订**

原文（L277）

> done 改写时机 = **spawn 成功且 run.started 观测**（desktop）/ 注入组装完成（cli），非 run 完成。

→ 建议替换

> done 表示目标会话已成功接收该消息。Desktop 以关联本批信封 id 的输入持久化成功为确认点，CLI 以对应 SystemInjection 实际追加并持久化成功为确认点。组装完成与 run.started 仅表示投递进行中。确认结果未知时先核对接收记录，明确未接收才重投。

**修订理由**　保持“送达与执行完成分离”的既有决策，同时避免出现已经确认却从未送达的消息。

建议明确批量投递的信封 id 与目标 Message.Id 的关联方式，允许使用独立投递记录，不要求修改 §11 #4 的会话记录契约。

### R3-M06 · §7.2 / §8.2　信封独占无法保证会话独占

**P0 阻塞**

[JsonlMessageStore.cs:11](../../src/InsightaAI.Agent/Storage/Sessions/JsonlMessageStore.cs#L11) 声明了存储层的并发前提。

> 并发假设：一会话一进程（run IPC 子进程独占会话、chat 单进程），不设轻量锁。

当前 §7.2 只能保证双方不会正常认领同一封消息。考虑下列时序。

1. Desktop 认领消息 M，准备唤醒 B。
2. 用户同时通过 CLI resume B。
3. CLI 没有抢到 M，跳过该条。
4. CLI 继续执行用户自己的任务。
5. Desktop 同样成功启动 B。

两个进程现在共享同一份会话历史。

风险还包括 [SessionManager.cs:52–59](../../src/InsightaAI.Agent/Storage/Sessions/SessionManager.cs#L52) 的历史替换逻辑。它先清空消息再逐条追加，并发压缩可能覆盖另一个进程的新消息。

Desktop 内部也存在窗口。[bridge.ts:137–183](../../../InsightaAI.Agent.Desktop/packages/backend/src/insighta/bridge.ts#L137) 检查 running 后需要等待异步 spawn，随后才设置 running。

**建议修订**

原文（L402）

> 谁先 rename 成功谁处置，落败方按 ENOENT 跳过该条。无锁、无协调进程。

→ 建议替换

> claim 仅裁决单条消息处置权。所有实际写入会话历史的进程须在加载历史前取得以 kernelId 为键的跨进程独占权，退出时释放。Desktop 在首次异步启动操作前预留 starting 状态，统一协调人工输入、watch、空闲钩子及 Held 批准。会话忙时保留消息待投，不消耗失败重试次数。

**修订理由**　这是现有存储层的必要并发条件。可以使用随进程退出释放的临时互斥机制，保持 Execution 不落盘的既有决策。

### R3-M07 · §5.2 / §5.4 / §7.3 / §8.4b　双消费者执行不同的 inbound 策略

**P1 阻塞**

目标 B 在 Desktop 中设置 `handoff=refuse`，随后发生以下情况。

1. B 正在 running。
2. A 向 B 发送 handoff。
3. Desktop 按 §8.2 第四步跳过 running 会话，尚未执行 refuse 裁决。
4. B 到达 stop 边界。
5. CLI 无法访问 ui-prefs，采用 handoff 默认 allow。
6. 消息注入成功并转为 done。

`ask` 同样可能被绕过。

问题还延伸到了自动唤醒。Desktop 自己 spawn 的也是 `run --session`，并不天然代表人主动 resume。一条已经准入的 wake 消息，可以间接触发 CLI 排空其他尚未准入的消息。

**建议修订**

原文（L350）

> CLI 读不到 ui-prefs → 按 §3.1 `config.json` / §6.2 type 默认矩阵兜底。

→ 建议替换

> 两个消费者必须使用同一份有效 inbound 裁决。Desktop 持有用户偏好编辑权，将消费所需的限制同步至中立策略源，或向托管 run 提供具备更新语义的策略快照。CLI 无法确认显式限制时不得放宽。人工 resume 仅豁免自动开轮门，自动唤醒 run 无此豁免。turn-start 与 stop 两处执行同一裁决规则。

**修订理由**　`refuse` 和 `ask` 属于消息准入约束，必须跨消费点成立。策略镜像可以独立存放在 inbox 下，不涉及会话记录扩展。

### R3-M08 · §3.4 / §5.2 / §6.2 / §11 #10、#13　特权 type 与来源没有形成绑定

**P1 阻塞**

现有 schema 允许 `type` 和 `from.kind` 独立取值，后续却分别使用它们决定特权行为。

| 组合 | 当前可能出现的结果 |
|---|---|
| `followup + session` | 获得用户消息的恒 allow |
| `followup + im` | 恒 allow 与 IM 强制 ask 冲突 |
| `subagent + session` | 获得 subagent 默认 wake，但避开按 `from.kind` 执行的 #13 校验 |
| `scheduler + session` | 获得预授权触发器的默认 wake |
| `followup + user`，直接写盘 | 仅凭自声明身份享受准入豁免 |

另外，§6.2 的续聊放宽规则可能将 #13 已经降级为 passive 的信封再次升级为 wake。

**建议修订**

原文（L381、L387）

> followup……恒 allow，矩阵豁免。
>
> 同 `contextId` 续聊可放宽一档。

→ 建议替换

> 注册表同时规定各 type 允许的来源组合及授权前提。followup 豁免仅适用于经目标会话受信输入面确认的用户消息，普通发送工具不得声明该身份。subagent、scheduler 按对应凭证规则裁决，缺失凭证不得取得特权。IM 强制降级及凭证校验失败产生的 delivery 上限不可被续聊规则放宽。

**修订理由**　#10 授权的是用户追加任务，#13 授权的是实际父子关系。文件中的枚举本身无法证明这两件事。

这里接受 §5.2 的明文同账户威胁模型。若不提供可信来源证明，则应明确记录可伪造边界，避免把身份声明当作已经验证的授权事实。

### R3-M09 · §5.5 / §6.1 / §8.2 / §8.3　IM 的人工准入路径不可达

**P1 阻塞**

当前有四条同时成立的规则。

1. IM 的 wake 强制降级为 passive。
2. IM 默认 inbound=ask。
3. passive × ask 只点亮，不产生 Held。
4. CLI 对 ask 只注入占位，保留 pending。

因此正常 IM 消息永远无法进入文档描述的飞书 Held 卡审批流程。

§6.1 的“批准后唤醒”又与 §8.3 的“im 永不进 desktop spawn 路径”矛盾。这会造成消息永久滞留，直至积压上限。

**建议修订**

原文（L372）

> im 消息……desktop 弹批准条……批准 → 重走投递按 wake 唤醒。

→ 建议替换

> v1 IM 消息强制 passive。ask + passive 默认仅点亮，人主动打开未读消息时可进入 Held 审批。批准结果绑定目标、消息 id 及内容，授权后续合法排空读取，不自动 spawn。拒绝转 failed(refused)。主动批准并唤醒留待 IM wake 能力开放时定义。

**修订理由**　保留 #1 的 IM 权限约束与 #9 的正文可见性门，同时补齐一条真实可达的批准路径。需要同步定义批准结果如何跨进程、跨重启生效。

### R3-M10 · §8.1 / §8.5　`runs map` 有映射并不代表真人打开过会话

**P2-① 阻塞**

[aware-backend.ts:220–238](../../../InsightaAI.Agent.Desktop/packages/backend/src/insighta/aware-backend.ts#L220) 的 `listAllSessions()` 会遍历历史会话，并为尚无映射的会话调用 `registerHandle()`。

[projects.ts:123–128](../../../InsightaAI.Agent.Desktop/packages/desktop/src/renderer/src/stores/projects.ts#L123) 加载项目列表时就会调用该方法。

这意味着 Desktop 重启后，单纯加载项目列表便可能让全部历史会话进入 `runs map`。那些此前已开启自动接力偏好的会话将被误判为 mounted。§8.1 最重要的冷启动安全门会因此失效。

**建议修订**

原文（L417）

> 本进程打开过/跑过（runs map 有映射），当前无 run。

→ 建议替换

> mounted 资格由本进程内独立维护的显式用户激活记录决定，仅真人主动打开会话或主动提交任务可授予。列表枚举、LAN 预注册、启动恢复、反向索引建立及自动唤醒均不授予资格。自动唤醒须同时满足 mounted 资格与 #8 的 per-session 开关。

**修订理由**　当前 `runs map` 已承担寻址、历史恢复、LAN 兼容等多种职责，无法单独证明用户意图。

建议增加“重启 → 加载完整项目列表 → 不打开任何会话 → 零自动 spawn”验收。

### R3-M11 · §8.4b / §11 #11　Stop 策略评估不能直接承担消息消费提交

**P2-② 阻塞**

实际管线的调用顺序与文档假设存在关键差异。

| 实际代码 | 行为 |
|---|---|
| [StopDecisionPipeline.cs:111–138](../../src/InsightaAI.Agent/Stop/StopDecisionPipeline.cs#L111) | 先调用全部策略 |
| [L149–176](../../src/InsightaAI.Agent/Stop/StopDecisionPipeline.cs#L149) | 再判断 Hard/Soft 预算是否放行 |
| [L178–187](../../src/InsightaAI.Agent/Stop/StopDecisionPipeline.cs#L178) | 合并反馈，生成注入消息 |
| [AgentLoop.cs:308–315](../../src/InsightaAI.Agent/AgentLoop.cs#L308) | 最后实际追加历史 |

假如 `InboxStopPolicy.EvaluateAsync()` 已经完成 claim、组装和 done，随后管线因为轻推预算用尽而放行，消息就会被静默消费。

另有三处需要一起处理。

- 700 字上限由 [Normalize()](../../src/InsightaAI.Agent/Stop/StopDecisionPipeline.cs#L216) **逐策略截断**，随后才合并。文档称其为合并反馈共享上限，与实码不符。Inbox 单策略内部仍可能截掉部分信封。
- [AgentFactory.cs:358–364](../../src/InsightaAI.Agent.Cli/Services/AgentHost/AgentFactory.cs#L358) 将非交互 FullAccess run 装配为 Hard。现有 Mode 是整条管线共享的，无法直接兑现 Inbox 固定 Soft。
- `AgentConfigOverride is null` 同样匹配[普通 chat](../../src/InsightaAI.Agent.Cli/Apps/Chat/ChatApplication.cs#L175)，单独使用该条件会违反 §1.3 的 chat 不排空决策。

**建议修订**

原文（L476、L484）

> 加入……Policies 列表即可。
>
> 逐条 claim……合并摘要注入……注入组装完成后逐条 done。

→ 建议替换

> InboxStopPolicy 在评估阶段仅生成候选。管线确认允许继续并确定可完整容纳的消息后，执行认领与注入，实际持久化成功后逐条确认。未入选、被截断、预算耗尽或最终放行的消息不得完成消费。Inbox 使用独立的一次 Soft 上限，显式限定普通 run 宿主，排除 chat、profile 与子代理。

**修订理由**　当前 StopDecision 是判断接口，缺少消费成功与放弃消费的反馈通道。

这里需要小规模结构性调整，建议在 P0 就保留“准备、确认、放弃”三个阶段的契约。

### R3-M12 · §8.2–§8.4 / §8.7 / §11 #3　投递投影丢失回信关联与真实消息来源

**P2-① 阻塞**

当前 Desktop task 文案只包含 summary 和 refs，CLI 注入则多出 body。两条路径均未明确携带原消息 id、`contextId`、回信地址。

假设 B 同时收到 A、C 两个会话的 handoff，合并进入一次 run。

- B 如何确定每份工作应该回复谁？
- 回复工具如何取得正确的 `replyTo` 和 `contextId`？
- 若 followup 的完整指令位于 body，stop 消费失败后落入 Desktop 空闲钩子，是否只剩 200 字摘要？

此外，[Agent.cs:735–748](../../src/InsightaAI.Agent/Agent.cs#L735) 会将普通 `--task-file` 内容构造成用户输入，并触发用户消息事件。Desktop 的 [event-mapper.ts:301–314](../../../InsightaAI.Agent.Desktop/packages/backend/src/insighta/event-mapper.ts#L301) 也会将其渲染为用户消息。

如果防环使用该事件作为真人介入信号，每次自动唤醒都可能重置计数。

**建议修订**

原文（L460）

> task 文案 = 固定模板 + summary + refs 路径清单……多条堆积合并投递。

→ 建议替换

> Desktop 唤醒与 CLI 注入采用统一的逐消息投影契约。每条保留消息 id、contextId、来源与可用回信地址，按 type 携带完成任务所需的正文或可解析指针。合并投递必须保留消息边界。自动唤醒携带宿主确认的运行来源，以系统注入语义进入历史。防环计数仅由实际真人输入重置。

**修订理由**　#3 的回信机制与 §8.7 的防环机制都依赖这些信息。当前信封具备关联字段，但消费投影没有保证它们能抵达实际使用者。还需同步检查 Desktop 的 [agentTurnStart 兼容回退](../../../InsightaAI.Agent.Desktop/packages/backend/src/insighta/event-mapper.ts#L366)，防止缺失用户事件时又从 Input 合成用户消息。

## 二、Minor

### R3-m01 · §2.3 / §4.4 / §8.2　目标不存在时的 `failed` 没有落盘位置

§2.3 要求“不建目录”，§4.4 却要求 `target_absent` 从 pending rename 为 failed。发送前发现目标不存在时，根本没有 pending 文件。

**建议修订**

原文（L53）

> 目标无会话记录……投递裁决直接 `failed(target_absent)`，不建目录。

→ 建议替换

> 发送前确认目标不存在，返回 target_absent 发送错误，不创建信箱目录。已发布消息在消费时发现目标不存在，原地转 failed(target_absent)。目标资格以可寻址主会话记录为准，目录存在性仅作辅助检查。

**修订理由**　区分发送失败和已入队消息的投递失败。当前存储已分离 SQLite 索引和磁盘目录，[SqliteSessionStore.cs:106–110](../../src/InsightaAI.Agent/Storage/Sessions/SqliteSessionStore.cs#L106) 的主会话查询还会过滤子会话。

### R3-m02 · §3.2 / §3.4　type 允许任意字符串，却直接承担物理路径段职责

未知 type 允许前向兼容，但没有路径词法限制。Windows 设备保留名、尾随空格或句点、路径分隔符、过长名称都可能造成协议分叉。

仓库已有 [SessionPathGuard.cs](../../src/InsightaAI.Agent/Common/SessionPathGuard.cs)，可以借鉴其白名单原则。

**建议修订**

原文（L144）

> 字符串；未知 type 按 §5.2 保守默认处理（不毒丸）。

→ 建议替换

> type 必须满足限定长度的规范小写 ASCII 路径段词法，并排除 Windows 保留设备名。只有词法合法但未注册的 type 才适用前向兼容规则。扫描器不得沿符号链接或目录联接越出 inbox 根目录。

**修订理由**　未知业务类型与非法文件系统名称需要分别处理。Windows 设备名及其扩展名形式均有[明确保留规则](https://learn.microsoft.com/en-us/windows/win32/fileio/naming-a-file)。

### R3-m03 · §3.2 / §3.7 / §4.6　读取失败与毒丸的边界未定义

杀软锁定、共享冲突、访问拒绝、磁盘读取失败都可能发生在解析之前。若复用现有 [JsonStateFile.TryReadAsync()](../../src/InsightaAI.Agent/Common/AtomicFile.cs)，这些异常会与 JSON 损坏一起退化为 default。

`File.Move` 的 `IOException` 也不只代表短时锁或目标存在。[.NET 官方异常契约](https://learn.microsoft.com/en-us/dotnet/api/system.io.file.move?view=net-9.0)还包含一般 I/O 错误。

**建议修订**

原文（L321）

> 无法解析 / 必填缺失 / 未知高 version → `dead`。

→ 建议替换

> 仅在成功读取完整字节后确认存在编码、JSON 或 schema 错误时进入 dead，已确认超出硬性大小上限的文件可提前隔离。读取失败、共享冲突、访问拒绝及磁盘异常保留原状态，按错误类别退避或告警。源消失须区分正常竞争和父目录消失，发布阶段不得将 tmp 缺失直接解释为已发送。

**修订理由**　瞬时基础设施故障不能永久终态化一条合法消息。

### R3-m04 · §3.4 / §4.3 / §4.4　协议内部字段与尺寸上限相互冲突

一条合法的 64KB 信封在首次失败时追加 `_attempts`，就可能超过接收上限。回滚后重新扫描会把合法消息当成毒丸。

同时没有规定发送方自行提供 `_attempts`、`_failure` 的处理方式。

**建议修订**

原文（L159）

> 信封整文件 ≤64KB。

→ 建议替换

> 对发送方信封与消费者内部状态元数据分别设限。发送方禁止提供保留的内部字段。消费者生成的 `_attempts`、`_failure` 不占用业务信封额度，并受独立上限约束。接收端在完整解析前执行文件大小防御性检查。

**修订理由**　合法信封经过协议自身允许的状态迁移后，应继续满足合法性约束。

### R3-m05 · §4.1 / §4.3 / §4.4 / §4.6　失败裁决存在互斥规则

§4.3 要求权限拒绝和裁决失败立即回滚，§4.4 与 §6.1 又要求拒绝直接终态化。§4.1 状态图还画出了 claim → dead，§4.4 明确禁止该入口。

**建议修订**

原文（L281）

> **明确失败**（spawn 失败、权限拒绝、裁决失败）：消费者**立即**回滚 pending。

→ 建议替换

> 可重试的执行准备失败进入带计数回滚。确定性准入拒绝、地址错误、目标消失直接进入对应 failed 终态。毒丸在认领前由 pending 进入 dead。会话忙、短时 I/O 故障及预算未入选不消耗执行重试次数。

**修订理由**　应以一张完整迁移表作为状态机权威定义，至少列出源状态、条件、目标状态、是否计数和竞争失败处理。现有状态图需要同步更新。

### R3-m06 · §4.2 / §9　租期时间与 GC 时间缺少异常时钟语义

- 时钟回拨会使 claim 在较长时间内无法到期。
- 时钟前跳可能同时回收大量仍有效的 claim。
- done 文件名不包含完成时间，若使用 `createdAt` 或原始 mtime，积压七天后刚消费的消息可能马上被 GC 删除。

**建议修订**

原文（L276、L521）

> 判定依据 = 文件名内嵌 ts。
>
> done：保留 7 天后清理。

→ 建议替换

> 持久化时间采用 UTC epoch 毫秒。进程内等待使用单调时钟。对未来时间戳、异常大时间跳变及批量异常过期执行告警与保守回收。终态保留期从状态实际完成时间起算，缺少可信完成时间时以首次观察终态的时间兜底。

**修订理由**　同机共享时钟解决了机器间偏差，仍需处理时钟自身变化。保留期也直接决定幂等保证持续多久。

### R3-m07 · §3.2 / §8.2 / §9　现有 ChannelWatcher 的降级轮询实际看不到信封

[watcher.ts:119–141](../../../InsightaAI.Agent.Desktop/packages/backend/src/tools/channel-watch/watcher.ts#L119) 的 `scanSnapshot()` 固定遍历两层 `root/topic/file`。Inbox 实际需要三层 `root/endpoint/type/file`。轮询遍历到 type 时发现它是目录，直接跳过。

另有一个独立问题。watch 正常运行但丢失最后一次事件时，没有后续事件触发全量扫描。Windows 的 [ReadDirectoryChangesW 文档](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-readdirectorychangesw)明确提到缓冲区溢出会丢弃整批变更。

**建议修订**

原文（L94）

> desktop ChannelWatcher 已实现……直接复用。

→ 建议替换

> 复用 ChannelWatcher 的监听生命周期与降级框架，替换为识别 endpoint/type/file 的 Inbox 扫描器。无论 watch 是否正常，均须独立执行周期性事实核对。启动、会话激活、run 退出和策略变更也触发对应扫描。

**修订理由**　降级模式必须能够发现新增信封，租期回收与 GC 也不能依赖恰好发生新的文件事件。

### R3-m08 · §2.3 / §9　整目录归档与迟到发布存在竞争

GC 检查 endpoint 全部终态后，写方仍可能在目录移动前发布新 pending。整目录归档会把这条刚刚发送成功的消息一起移出扫描范围。

另外，Desktop 的 [deleteInsightaSession](../../../InsightaAI.Agent.Desktop/packages/backend/src/insighta/session-ops.ts#L75) 本身就调用 CLI `sessions delete`，两个入口各追加一次清理会形成重复处置。

**建议修订**

原文（L523–524）

> 全部信封为终态 → 整目录归档。
>
> desktop……与 CLI……各自追加一步。

→ 建议替换

> 发布、删除与孤儿归档按 endpoint 协调。GC 在保护范围内重新确认目标状态及目录内容，存在活动 tmp、pending 或 claim 时退出。优先逐文件归档终态，最后仅删除空目录。会话删除联动收敛至共享删除入口，覆盖单删与项目批量删除，允许幂等补偿。

**修订理由**　避免已成功发布的消息进入没有消费者的归档区，也避免两个删除入口重复写入失败注记。

若保留无协调的整目录移动方案，本项应提升为 Major。

### R3-m09 · §7.3 / §8.4 / §11 #9　无正文占位仍然暴露原始信封读取入口

#9 要求未批准的正文不得进入模型上下文，占位却包含信封真实路径。

现有 [FileReadTool.cs:68–86](../../src/InsightaAI.Agent/Tools/BuiltIn/FileReadTool.cs#L68) 支持读取绝对路径。会话可能已经持久化 `read_file` 的 AllowAlways 权限。[SecurityPolicyHook.cs:15](../../src/InsightaAI.Agent/Security/SecurityPolicyHook.cs#L15) 当前只约束 bash。

这会留下从占位信息到正文的间接读取通道。另一条已经准入的 handoff 也可能通过 refs 指向待批信封。

**建议修订**

原文（L468）

> 只注入无正文占位（条数 + type + from 类别 + 信封路径）。

→ 建议替换

> 模型侧占位仅提供数量、受控类型枚举、来源类别及不透明消息标识。真实文件路径仅供人工审批界面使用。未批准正文不得经总线投影或 refs 自动展开进入上下文。明确同账户任意文件访问能力下的隔离边界。

**修订理由**　保持 #9 的准入意图。删除真实路径可以减少意外读取，但如果要求 FullAccess 模型也绝对无法读取，则需要独立的工具访问隔离能力，应另行定义。

## 三、Nit

| 编号 | 章节 | 问题与建议 |
|---|---|---|
| R3-N01 | §3.3 / §3.4 / §3.5 | `payloadType` 约定写成 `{type}.{n}`，示例实际使用 `handoff.v1`。统一为 `{type}.v{n}`，并明确与 `payloadVersion` 的一致性。 |
| R3-N02 | §2.3 / §3.3 | `to.role` 注释称 session 恒 null，与别名和 teams 审计附注冲突。改为可空、仅审计、不参与物理寻址。 |
| R3-N03 | §3.4 | ULID 校验补充首字符 `0–7`、规范大小写及完整 128 位范围。26 位 Base32 能表达 130 位，应拒绝溢出值，参见 [ULID 规范](https://github.com/ulid/spec#overflow-errors-when-parsing-base32-strings)。同时明确 200 字符的 Unicode 计数口径及 KB 的字节定义。 |
| R3-N04 | §4.5 / §9 | `target_deleted` 指向不存在的 §9.3。另建议明确 `_archive/` 的内部目录布局与同名归档冲突策略。 |
| R3-N05 | §10 P1 | 验收仍写“四 type”，实际已经有五种注册 type。建议以注册表驱动测试，包含缺省 delivery、非法组合、未知 type 和强制降级。 |

## 四、建议补充的关键验收用例

现有 §10 的验收以正常路径和单次失败为主。建议优先增加以下故障注入及交错测试。下表列出预期断言，尚未执行。

| 编号 | 场景 | 必须成立的断言 |
|---|---|---|
| T01 | Node 发布过程中消费者持续扫描 | 零字节 pending 从未可见 |
| T02 | 同 id 双写方并发，期间第三方 claim | 始终至多一份可消费实例 |
| T03 | 旧消费者写好回滚 tmp 后暂停，待他人回收再恢复 | 不重建旧 claim |
| T04 | Held 卡过期后重新认领，再点击旧批准按钮 | 旧审批无效 |
| T05 | `run.started` 后、本轮输入落盘前杀进程 | 不产生无接收记录的 done |
| T06 | 人工 CLI resume 与 Desktop 自动唤醒同时发生 | 同一会话至多一个历史写入进程 |
| T07 | Desktop 配置 refuse，目标正在运行 | turn-start、stop 均不注入正文 |
| T08 | Todo 已用完轻推预算，再收到 followup | followup 保持可投递 |
| T09 | 多条 followup 合并超过反馈长度 | 未完整入选的信封不被确认 |
| T10 | Desktop 重启，仅加载项目列表 | 所有历史会话保持 cold |
| T11 | 强制 watcher 降级，新建三级信封文件 | 轮询可发现消息 |
| T12 | 目标删除与发送、GC 同时发生 | 无 pending 被静默归档 |
| T13 | 满尺寸合法信封首次回滚 | 不因 `_attempts` 增长而进入 dead |
| T14 | 两个来源的 handoff 合并投递 | 回信分别保留正确的来源、replyTo 和 contextId |

## 五、总评

**可以保留现有架构方向及全部已拍板决策，但必须先补齐底座协议，再进入正式施工。**

| 阶段 | 必须先处理 | 施工判断 |
|---|---|---|
| P0 底座契约 | M01–M06 | **阻塞**。确定发布原语、状态族幂等、身份绑定、租约失效、接收确认、会话独占 |
| P1 通用协议 | M07–M09 | **阻塞**。统一准入权威来源、特权来源校验、人工审批可达路径 |
| P2-① handoff | M10、M12 | **阻塞对应接入**。修正 mounted 判据，定义完整投递投影及回信关联 |
| P2-② followup | M11 | **阻塞对应接入**。补齐 Stop 管线的消费确认能力 |

最值得优先处理的是 **M02、M04、M05、M06**。这四项分别决定同一消息能否被重复发布、失效消费者能否重新获得处置权、消息能否在未送达时被确认，以及同一会话能否被两个进程同时改写。

它们都会影响后续 Store 抽象和消费接口。一旦 P1、P2 已经建立在错误的原语之上，返工将同时波及 CLI 和 Desktop。

建议下一版聚焦三份规范性产物。

1. **完整状态迁移表**，包含认领代次、失败分类与所有竞争结果。
2. **统一准入裁决表**，覆盖目录身份、来源、授权、inbound、delivery 和消费点的优先顺序。
3. **投递确认契约**，定义何时取得处置权、何时确认送达，以及确认结果未知时如何恢复。

完成这三项并关闭 P0 的六条 Major 后，即可进入底座施工。
