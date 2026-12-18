# Inbox Phase 2：异步委托与 Follow-Up 收件箱

> 状态：v0.8（2026-12-16，Insighta 起草；pi 三轮评审闭环（一轮 4M/4m/3N、二轮三路 10M/7m/8N、三轮验证 + 机械修复）；元培拍板：turn 开始零特殊逻辑、FIFO、chat 不做、三值 origin 分流、并发沿用 4、**§8.5-7 三项已拍（缺省推导按错误代价最小 / reminder 置尾 / 幂等锚内嵌 id）**——**全部开放问题关闭，待 Codex 评审后进入实施**）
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

`delegate` 增加 `wait` 参数，默认 `true`（现有行为不变）：

- `wait=true`：现有同步语义，完整子代理结果直接作为 ToolResult 返回。
- `wait=false`：立即返回：

```json
{ "taskId": "<guid>", "childSessionId": "<id>", "status": "dispatched",
  "note": "The task runs in the background. Its completion arrives as an inbox message; keep working." }
```

`taskId` 同步登记到会话目录的**派发登记表**（见 §5.2）。

`delegate_batch` 每路条目同样接受 `wait`（单条粒度），混批允许。混批语义一句话写死：**`wait=false` 条目的派发期失败（目标不存在、参数非法）仍是同步硬错误、单路失败不传染（现有语义）；派发成功后的运行期失败不再同步报错，一律走失败信封**——两段失败归属以派发动作为界。

### 3.2 执行模型

- `wait=false` 时 Dispatcher 的调用转入**后台 Task**（会话级），主代理的工具调用立即结束，下一 round 正常继续推理。
- 后台任务沿用现有并发闸门（SemaphoreSlim(4)）——异步不等于无界，防止模型连环派发拖垮资源（元培拍板：沿用 4，与 delegate_batch 实测容量一致；实弹看后台任务排队延迟再议放宽）。
- 后台任务的生命周期**绑定主进程存活**：主进程退出时后台 Task 取消、Insighta 子代理子进程随 IPC 管道断开而终止；pi 外部进程独立存活（见 §5.2 的对账语义）。
- **CancellationToken 来源**：后台任务不得复用工具调用的 CT（`wait=false` 返回后该 CT 作用域即结束），必须挂接到进程/会话生命周期 token。`PublishNotificationAsync` 无 AsyncLocal/同步上下文依赖（代码已核实），从后台 Task 调用本身可行；其返回的提示串原本拼进同步 ToolResult，异步路径下该通道作废——发布失败的反馈改写登记条目状态 + Warning 日志（见 §5.2 状态机；登记更新的失败处理必须独立于发布 try 块，见 §5.2）。
- 完成时**不再向 ToolResult 拼接通知**（ToolResult 早已返回），改走 `NotifyParentAsync` 发完成信封，payload 携带结果 preview 与 artifact 引用（与同步路径的产出一致，含 `PreferPersistence` 的 artifact 落盘）。

### 3.3 审批姿态（约束，非选项）

异步子代理无人值守，审批**强制 Silent**（不透传弹窗——父代理可能正在别的工具调用里，弹窗无人在场）。执行能力沿用宿主 deny_list 继承 + Profile 收紧的既有约束。`wait=false` 且宿主为交互式 chat 时，派发前由 TerminalPermissionHook 正常审批的是**派发动作本身**，不是任务内部的工具调用——这一句要在工具描述里向模型讲清楚。

### 3.4 深度与复用

深度 1 约束不变（异步子代理同样不能再 delegate）；`agent_id` 省缺克隆、命名定义查找、pi 外部通道全部照旧。**pi 通道天然适合异步**：进程独立、`--mode json` 契约稳定，只是事件流消费从「阻塞到 settled」改为「后台 Task 消费到 settled」。

## 4. Follow-Up 收件箱扫描

### 4.1 挂载点与时机（元培拍板：任务收尾时，非 turn 开始时）

挂载在 `StopDecisionPipeline`：模型自然停止（无 tool call）→ 现有 todo 检查之后、放行之前 → **扫描本会话 endpoint 的 queued 信封**。

**闭环时序（元培拍板收敛：新信封零特殊逻辑）**：

```
T0  新信封到达 → 入队 queued（现有 SendAsync，无新机制）
T1  turn N 开始：无主动动作——积压经上一轮注入/物化或 resume 消费已在模型上下文
T2  模型处理已在史的消息；期间新信封继续到达，入队不动
T3  模型自然停止 → 管线扫 queued → 非空（含 T2 新到的）→ **human 信封按 FIFO 物化为 user message，机器信封（self/system）合并注入一条 reminder 置尾作「本批次工作清单」** → 接起来处理
T4  处理完再停 → 本轮放行（turn 级预算）
T5  若 T3 中又派了新异步任务（running）→ 不阻塞停止 → 完成信封等下一轮
```

新消息从到达（T0）到被处理（T3）最多延迟一个当前回合：没有调度器、没有唤醒、没有定时器，turn 开始不需要任何新代码——「停止时看一眼队列」就是接起任务的全部机制。

- 有新信封 → **按 §4.2 三值分流处理**：机器信封（self/system）摘除并合并注入一条 `<system-reminder>`（`Source=SystemInjection`——存储保留、UI 投影过滤、LLM 可见，现有机制），human 信封物化为 user message；模型接着处理；
- **机器信封的消费出口（评审补洞）：注入即摘除（Ack）**——注入走的 ReceiveAsync 挂租期、发收据、队列清空；摘要行与信封 id 随 reminder 永久入史，模型当轮未展开处理也不丢失（下一 turn 仍可按 id `read_file` 详情），且不会重复注入已处理信封。注入失败（写盘异常）同样不摘除，靠租期过期回队兜底；Soft 闸门已被本 turn 消费时未能注入的信封不摘除、保留在队列；
- 模型处理完再次停止 → **本轮放行**：轻推预算是 **turn 级**（`StopDecisionPipeline` 每 turn 重建，`_nudgeCount` 是实例字段）；队列已因注入/物化清空，无积压；若模型未处理已入史的信封内容，属模型自主决策（reminder 在史可回查），不是机制漏洞；
- 扫描为空 → 直接放行；
- **不变量：running 后台任务不阻塞停止**——策略严格只扫 queued 信封；模型派完任务立即停止必须放行，新任务的完成信封由下一 turn 停止或 resume 消费。

**与 todo 轻推的交互（同预算合并）**：todo 清单检查与收件箱扫描共用 `StopDecisionPipeline` 的 Soft 闸门（`_nudgeCount`）。拍板：**聚合为一条合并提醒**——todo pending 清单与信封摘要拼进同一条 SystemInjection，共享预算因此成为正确行为（预算耗尽时两者同时放行，不会出现一方饿死另一方）。

**不扫描的边界**：MaxRounds / MaxRoundsUnfinished 的强制收尾不触发 follow-up（收尾就是收尾，不让信封把最后一轮拉长）。

### 4.2 来源语义与两条通道

**三值 origin，「真人物化、机器注入」两通道（元培拍板）**——通道的真正判据是**来源是不是真人**，机器通知一律注入，真人消息一律物化：

| origin | 本质 | 通道 |
|---|---|---|
| `self`（agent 派的任务完成回执） | 系统通知 | **SystemInjection 注入摘要**：type/id/summary 一行，模型按需 `read_file` 读详情（全文是 artifact/子会话内容，本就不适合内联） |
| `system`（webhook / 监控告警等机器通知） | 机器产生，非真人（origin 仅定义消费侧语义；产生侧调度器/触发器不在本文范围，§2a 不引入定时任务能力） | **SystemInjection 注入**：通知本身即全部信息且通常短，默认内联全文。协议 `MaxBodyBytes=8KiB` 在**投递侧**校验（超限拒收），消费侧不存在超长场景；>8KiB 通知由**发送方**负责全文外置文件 + Body 放摘要 + 引用路径（告警源接入要求——投递失败即告警静默丢失，比延迟严重） |
| `human`（IM 消息 / 真人来信 / 另一会话的用户转发） | 用户输入，只是迟到 | **物化为正常 user message**：信封 payload 以 user role 追加进会话历史（无 `Source` 标记、无 system-reminder 包裹），内容组装来源标注 `[xxx 的微信消息 · <信封id>] 原文`（取自信封 payload 元数据的 sender 描述，内嵌信封 id 兼作幂等/对账锚（§8.7）；现 `InboxSender` 仅 Kind/Id，显示名走 payload 扩展）；UI 正常气泡呈现。**物化顺序：租期 → 物化入史 → Ack 摘除**（与 §5.2 先数据后状态同构，最坏交错=重复物化，属良性）；物化消息 id 复用**收据固定 id**（resume 路径先例），不得依赖构造器随机 id——两次物化不同 id 会绕过 desktop 判重 |

真人消息以「关于用户消息的通知」形式注入是语义错位——摘要降级 + read_file 两跳纯属多余，原文直进历史零损失。**用户可见性是 agent 行为可解释性的前提**：消息以 `[xxx 的微信消息 · <id>] …` 出现在会话里，用户看得见有人来信，agent 随后的响应动作就都在上下文里可解释——这与 Phase 1「所有工作可审计」一脉相承。

**处理顺序：FIFO，先处理历史积压（元培拍板）**。① 饿死防护——异步完成信封持续到达时，「先处理新的」会让积压永不落地，违背 §1「没处理就排队」的承诺；② 因果链——「review → 按意见改 → 再 review」类串行派发的完成顺序就是链条顺序，倒序处理会让模型看到「改完了」却不知道依据；③ 与 §7「排队即 FIFO」既有拍板一致。「先处理历史」的代价近零：新信封只是排队等下一轮，完成回执不会因晚读失效。积压过大时的展示层截断（只列最近 N 条 + 「另有 M 条更早的」）作为候选，实弹看积压频率再定，不预先实现。

**批量语义**：一次扫描物化该批次全部 queued human 信封，沿用 resume 消费的 4 封上限先例（上下文预算保护，余量留队列）；多条物化保持独立 user 条目（审计粒度），若 adapter 对连续同 role 有合并行为再议投影层处理。物化后队列空 → 下次停止直接放行，无循环。

**两条投递路径同一分流（评审补漏）**：扫描路径与 resume 消费路径必须走同一 origin 分流规则——`HandoffInbox.ReceiveAsync` 的注入块现将所有信封硬编码赋 `Source = SystemInjection`，须改为按 origin 分支（human → 无 Source 的 user message，机器 → SystemInjection），否则 human 信封在「无人扫描的间歇期到达、下次 resume 消费」时会以系统注入形态进史，恰是本节反对的语义错位。

### 4.3 来源区分

信封新增 `origin` 语义字段（复用 payload 元数据，不改协议），三值：`self` / `system` / `human`。origin 的职责是**消息元数据**（通道选择、审计、desktop 来源展示如 handoff 徽标）：

- `self`：注入摘要文案——成功「你派出的后台任务完成了」、失败「你派出的后台任务 X 失败了（原因摘要）」；失败是否重派问用户；
- `system`：注入通知（内联全文，见 §4.2）；
- `human`：物化为 user message + 来源标注，origin 与 sender 元数据保留供审计与展示；
- **存量兼容默认推导**：现有同步委托路径发出的完成信封不带 origin——消费侧按 `senderId` 命中**登记表条目**（`taskId`（== invocationId）或 `childSessionId`）推导为 `self`（pi 通道的 senderId 是 pi 会话 UUID/invocationId，非子会话 kernel id——锚登记表对两通道都成立）；Phase 1 的 handoff 信封（唯一真人转发形态）都是真人消息，缺省推导为 `human`。未知 sender 缺省**按错误代价最小**（§8.5 拍板）：`type=subagent` 不命中登记表 → 保守注入并标注「来源不明的子代理通知」（信息无损，模型 read_file 自查）；`type=handoff` → 维持 human。JSON 反序列化容忍新字段，协议层向前兼容。

**轻推预算归位**：human 物化后模型的响应是正常对话轮，不占 follow-up 轻推预算——`_nudgeCount` 只约束机器类注入（self/system）与 todo 轻推。**计数语义：按 reminder 注入与否计（+1），不按信封数计**——批次含 human 物化不影响计数，纯 human 批次零注入零计数。

### 4.4 chat 场景（元培拍板：先不做）

Phase 1 中 chat 只对账不消费（reconcileOnly）。follow-up 扫描**对 chat 主代理不开放**（2026-12-16 拍板）：chat 有用户在场，遗留信封靠对账路径（reconcileOnly）已可覆盖；run 通道是异步委托的主场景，先在 run 上把机制跑通，chat 的开放与否等实弹后有真实体感再议。

## 5. 孤儿任务生命周期

### 5.1 两个分支

**分支 A：主进程存活，任务完成**——后台 Task 消费 settled → `NotifyParentAsync` 发完成信封 → follow-up（或下次 resume）消费。全链现有设施。

**分支 B：主进程退出，任务中断/失联**——后台 Task 取消、通知无人发。兜底是**派发登记表对账**：

### 5.2 派发登记表（Phase 2 唯一的新存储）

会话目录新增 `dispatches.json`（`SessionTodoStore` 同族：原子写、损坏回落空表）：

```json
{ "version": 1, "entries": [
  { "taskId": "...", "childSessionId": "...", "adapterKey": "insighta|pi",
    "dispatchedAt": "...", "summary": "Review the inbox design",
    "state": "running | completed | failed" } ] }
```

pi 外部通道无 Insighta kernel 子会话：`childSessionId` 置空，真孤儿 fallback 的探测路径由 `taskId`（== invocationId）派生 `pi_sessions/{invocationId}/`；insighta 通道两字段均有值。

- 派发（wait=false）写入 `state=running`；后台 Task 在**发布信封成功后**将条目置 `state=completed`（或 failed）——**顺序：先发信封、后改登记**（评审修正：反序「先清登记后发信封」在「清理成功、发布抛异常」时静默丢失结果且对账失去唯一线索；正序的最坏交错是「信封已达、登记仍 running」→ resume 对账多问一次，有 Phase 1 收据幂等兜底，属良性重复）。
- **终态判定两级信号**：主信号 = 登记条目自身状态（后台 Task 存活期间写 running→completed/failed，可信）；子会话目录启发式（messages.jsonl 末行为完整 assistant 消息且无悬空 tool_call，读取须容忍主进程退出留下的尾部残行）仅作 **pi 真孤儿**（进程被杀、状态标记缺失）的 fallback。三态从「猜文件」变为「读状态」。
- **resume 对账**（消费点已有）：逐条检查登记表——
  - 条目 `completed` + 队列中无对应信封（发布失败残留）：模型提示「任务 X 已完成但通知未送达，是否读取结果」；
  - 条目 `running` + 信封已在队列（主进程死于「发布后、登记更新前」窗口）：模型提示「任务 X 已完成，通知待处理」；
  - 条目 `running` + pi 独立跑完（子会话终态 fallback 命中）：模型提示「上次派出的任务 X 看起来已完成，是否读取结果」；
  - 条目 `running` + 半途/无终态：模型提示「任务 X 上次被中断，是否重派」；
  - 决策权在用户（元培拍板语义：**拿出来问，不自动续跑**）。模型行为约定写入 Layer 1 / 工具描述，不硬编码交互。
- 状态枚举（三态，评审修正）：`running` / `completed` / `failed`。原 `completed-publish-failed` 删除——发布 catch 降级时信封**根本未落盘**（fsync+Move 原子语义），「信封已达但反馈异常」无真实触发点；发布失败映射为 `completed` + 队列无信封，对账 bullet 1 覆盖。终态条目**必须保留**（是发布失败后的唯一恢复通道，见 §8.4），滚动清理保留近 10 条。
- **登记更新的失败隔离**：登记写入不得放进 `PublishNotificationAsync` 的发布 try 块（catch 会把登记写失败误报为「通知不可用」，归因错位；放 try 外穿透则把已成功的子代理运行翻转为 failed ToolResult）——登记写失败独立处理：Warning 日志 + 条目留 `running`，交对账兜底。
- **对账与坏收据隔离**：对账在 `ReceiveAsync` **之前**独立执行（读 dispatches.json + 探测子会话），不被 malformed receipt 阻断；坏收据维持 Phase 1 fail-loud（整次消费失败、要求人工恢复），不影响对账报告能力。

### 5.3 语义边界

- 遗留通知**跟着会话走**：在哪个会话派的活，哪个会话负责问。新会话不背旧会话的账。
- 真孤儿（子进程也被杀）：子会话无终态 → 对账报告「中断」→ 用户决定重派。静默丢失的任务在登记表里仍可见，不静默。
- 分离后独立完成的 pi 任务**可以救回**：pi 进程独立存活写完子会话文件，对账时发现终态 → 读取汇报。这是登记对账方案优于「纯放弃」的关键收益。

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

## 9. 测试与验收

- **契约**：`wait=false` 立即返回（ToolResult 不含子代理结果）；后台完成产生通知信封（payload 含 preview + artifact 引用）；同步路径行为零变化（现有 SubagentToolTests 全绿即证）。
- **follow-up**：模型停止 + 收件箱有信封 → 注入一次 → 处理 → 再停放行（复用 StopDecisionPipeline 测试骨架）；空收件箱零注入；MaxRounds 收尾不注入；**todo 轻推与收件箱同 turn 双触发 → 合并为一条提醒**；**派发后立即停止 → 必须放行**（running 不阻塞停止不变量）；**human 信封物化** → user message 入史（原文完整 + `[来源]` 标注、无 Source 标记）→ 信封摘除 + 收据 → 模型正常响应且不占轻推预算；**system 通知注入** → 内联全文（短通知）；**机器信封注入即摘除** → 队列清空、下一 turn 停止零重复注入（reminder 入史可回查）；**FIFO 顺序** → 多信封按到达序注入/物化；**origin 缺省推导** → self 锚登记表 taskId/childSessionId 命中、handoff 缺省 human；**失败信封路径** → 运行期失败 → failed 信封 → 失败文案 + 问是否重派；**物化失败不 Ack** → 信封回队、下次重试同 id；**坏收据隔离** → 对账报告仍完整产出、消费侧维持 fail-loud；**发布失败残留** → completed + 队列无信封 → 对账提示「已完成未送达」（进程存活场景，区别于 kill 交错）；**chat 不开放 follow-up** → reconcileOnly 回归；**登记写失败** → Warning + 条目留 running，不影响已成功运行的结果。
- **kill 交错（正序语义）**：kill 于「信封发布前」→ 登记 running + 队列无信封 → insighta 报中断 / pi 终态报「疑似完成待读取」；kill 于「信封发布后、登记更新前」→ 登记 running + 信封在队列 → 报「已完成，通知待处理」。
- **对账**：登记表 + 半途子会话 → resume 报告中断；pi 独立完成的子会话终态 → resume 可读结果；损坏 `dispatches.json` 回落空表（SessionTodoStore 同族回归）。
- **实弹**：IPC run 双任务——wait=false 派发 pi → 主代理继续干第二件事 → pi 完成信封落盘 → resume/follow-up 消费 → 结果可读。

---

*由 Insighta 起草于 2026-12-16，评审流程：pi-coder → Codex → 元培拍板*
