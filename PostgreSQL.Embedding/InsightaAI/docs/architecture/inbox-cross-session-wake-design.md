# 跨会话协同（active/passive）：Phase 2 简化形态协议增补

> **术语迁移（2026-12-28）**：投递档位 `wake` 更名为 **`active`**，与 `passive` 构成对仗（主动投递：附唤醒请求 / 被动投递：静默入队）。写侧只产出新值；读侧（`IsValid`）兼容存量 `"wake"` 信封，宿主判定时视为 `"active"`。文件名保留 `wake` 字样（历史名），本文件 `session_send` 的 `wake` 参数同步更名为 `active`（旧参数名作为别名继续接受）。

> 2026-12-28 元培拍板：父子代理保持同步调用，Phase 2 从异步委托转向**跨会话协同**——会话 A 完成后发信封通知会话 B 接手，desktop 唤醒 B。异步委托全量设计（见 `inbox-async-delegation-design.md` v0.20，含登记表/M-p 执行进程/follow-up 扫描/对账矩阵）**保留为储备，不实施**。

## 1. 协议三要素（CLI 侧，本次落地）

**信封**：`InboxEnvelope.Delivery` 新增 `"active"` 值（初版命名 `"wake"`，见术语迁移注记；handoff 类型专用，Phase 1 只允许 `"passive"`）。语义 = 请宿主在空闲时 resume 目标会话。payload、校验、落盘路径与 passive 完全一致。

**工具**：`session_send` 加可选 `active` 参数（boolean，默认 false）。false = passive（目标会话下次运行时读取，现行为零变化）；true = 信封带唤醒请求。旧参数名 `wake` 作为别名继续接受（读侧双读）。返回值 `delivery` 字段如实反映。~~发送前人工确认对话框~~（2026-12-28 权限化重构移除）：发送审批不再由工具内建 ask 面板承担，统一走权限体系——chat 侧 `TerminalPermissionHook` 审批卡、run IPC 侧 `permission.request` 帧，首用审批 + `allowAlways` 会话内免审；chat 与 run 注册条件平等，FullAccess 无审批直发。工具内建审批曾是与权限体系平行的第二套机制（不走 allowAlways、每次弹、preview 序列化还引入过中文 `\uXXXX` 转义缺陷），已整体拆除。

**发送守卫**：`HandoffInbox.SendAsync` 白名单从仅 passive 放宽为 `passive | active`。subagent 完成通知仍走 `NotifyParentAsync`（passive），不受影响。

## 2. 消费侧契约

**CLI 消费零改动**：resume 时 `ReceiveAsync` 读取全部 pending 信封，passive 与 active 同路径——active 只影响"何时开始读"，不影响"怎么读"。

**desktop 唤醒职责（另库实施）**：
1. channel-watch（Phase 1 已有）监听 `{target}/handoff/` 新信封文件；
2. 读到 `delivery == "active"` 的信封（历史值 `"wake"` 等同）→ 判定目标会话当前无活跃 run 且 desktop 空闲 → spawn `insighta run --session <target>`；
3. 忙则不动作——信封躺队列，目标会话下次被打开/resume 时自然消费（退化安全）；
4. desktop 不在场 → 同上，纯被动读取，无任何功能损失。

**去重与唤醒窗口约束**：
1. desktop 须记录已唤醒的 message id（至少进程内存级），避免同一信封重复唤醒；
2. **spawn 前必须复查信封是否仍 queued**——信封落盘到目标会话被唤醒之间存在竞态窗口：用户手动打开 B 会先消费信封，仅靠内存去重会在窗口期 spawn 一次空转 resume（无害但浪费），复查 queued 状态可消除；
3. 宿主重启后按信封的**已消费标志**判定。CLI 侧 ack 的落盘形态（desktop 侧消费时须匹配）：消费确认 = `{messageId}.json.receipt` 文件存在且 `Received: true`，且 queued 文件 `{messageId}.json` 已被改名（`.claim-*` / `.done` 为领取/完成标记）；**receipt 与改名两信号任一命中即视为已消费，不再唤醒**；
4. **watch 文件匹配模式**：`{target}/handoff/` 目录含 `.claim-*` / `.done` / `.receipt` 等 sibling 文件，desktop 的 watch 过滤必须只匹配 `{ULID}.json` 精确命名的新文件，禁止目录级"有新文件即唤醒"。

## 3. 能力边界（诚实声明）

- active 是**尽力而为的唤醒请求**，不是投递保证：desktop 不在场/忙时，信封退化为被动读取——这与 passive 的兜底语义完全一致，不产生新的失败模式。
- 父子代理通信保持同步 delegate（Phase 1 形态）：preview + artifact 回查、审批、通知全走既有路径。
- 异步委托（wait=false）本期不做；若未来需要，可在本协议上加执行者模型（储备设计见 v0.20 文档 §3-§5）。

## 4. 验收对照（本期 CLI 侧）

| 项 | 验证 |
|----|------|
| active 参数往返 | `HandoffInboxTests.Send_tool_active_flips_envelope_delivery`：active=true → 落盘 `delivery:"active"` 且返回 JSON `delivery=="active"`；默认 → `"passive"` |
| 别名兼容 | `Send_tool_accepts_the_wake_alias_as_active`：旧参数名 `wake=true` 仍产出 `delivery:"active"` |
| 被动语义零回归 | 既有 HandoffInboxTests 全绿；全量 Cli.Tests 357+ 全绿 |
| 守卫边界 | `SendAsync_rejects_non_handoff_delivery`（非法 delivery ArgumentException 且不落盘）；ReadBool 报错路径 `Send_tool_reports_error_on_non_boolean_active` |

desktop 唤醒环节的实弹验证（watch → spawn resume → 消费，含 `delivery` 值迁移适配）由 desktop 仓另行验收。

## 5. session_send 审批与 allowAlways 撤销语义（2026-12-28 实测追补）

实弹跨会话协同测试（会话 `30e6dbfb83aa` ↔ `4be09d28332d`，desktop InboxWakeWatcher 唤醒链路）中确认的行为，固化于此：

**审批形态**：`session_send` 首用弹出标准权限审批卡（工具名 + 模型原始参数文本——无序列化环节，中文天然可读）；`AllowAlways` 后会话内免审（`permissions.json` 持久化供 resume 预填）。

**撤销语义（重要）**：**撤销当前会话的 allowAlways = 重启会话**。手动编辑/删除 `sessions/{id}/permissions.json` 只影响下次启动的预填，**不影响运行中进程**——授权集合已加载进内存 `HashSet`，实测中删除文件后同会话再次调用依旧免审（且 `HashSet.Add` 返回 false 不触发快照重写，删除得以在磁盘上保留）。这是设计内行为：会话级授权的生命周期本来就是进程内，文件是跨进程（resume）的预填载体。不要为此引入 hook 定期重读文件（一致性代价大于收益）。

**IPC 帧变化**：run IPC 下 `session_send` 的审批从 `ask.request` 帧改为标准 `permission.request` 帧；desktop 侧 permission 链路通用（按帧 id 回写、与工具名无关），零改动天然适配。

## 6. Inbox 终态文件 GC（2026-12-28 追补）

**问题**：消费后的终态文件（`.done` / `.receipt`）此前无任何清理，随投递量单调增长；发布侧 `HasPublished` 为幂等每次全盘扫描所有会话目录的状态文件——扫描成本随积累线性上升（Phase 2 遗留，原代码注释已标记）。

**方案（墓碑式 GC，`SweepTerminalFiles`）**：`ReceiveAsync` 尾部顺手清理，条件 = `receipt.Received == true` 且 `receipt.MessageId` 已在会话消息历史中（此时历史本身就是防重复投递的证据，receipt 冗余）。动作：`.done` 从信封全文截断为 **0 字节墓碑**（`HasPublished` 只查文件名存在性，幂等信号保留——同 id 重发拦截不变），`.receipt` 删除。**保守条件**：receipt 缺失/损坏/未 Received/MessageId 不在历史 → 一律不动。**`.failed` / `.dead` 保留**：它们是"信封已死"的唯一记录，罕见，删除会削弱对同 id 的重放保护。

**删除会话**：`DeleteSessionAsync` 在会话移除后删除整个 `inbox/{id}/` 子树并尽力回收该会话终态文件的 id 锁槽（锁槽 `OpenOrCreate` 重建，删除安全；正被持有的句柄删除失败即跳过）。对已删除会话的重发由 `PublishAsync` 的目标会话存在性检查拦截，不依赖终态文件。

**锁文件（`_locks/*.lock`）**：持久锁槽位 + `LockFileEx` 字节范围锁是刻意的安全设计（进程崩溃 OS 自动释放句柄，无死锁）。`session-*` / `target-*` 槽位永不删除；`id-*` 槽位平时保留复用，仅在会话删除时随终态文件尽力回收——正被持有的槽位删除必因 sharing violation 失败并被跳过（`InboxFileLock` 以 `FileShare.ReadWrite` 打开、不含 `FILE_SHARE_DELETE`），空闲槽位删除后由 `OpenOrCreate` 重建，不存在解锁-删除-重建竞态窗口。0 字节、增长慢，无害。sweep 与子树删除均为 best-effort：瞬时句柄（杀软/索引器/备份）只导致跳过 + Warning 日志，绝不令投递成功后的 receive/delete 失败。

## 来源与关联

- Phase 1 设施：`session_send` / `HandoffInbox` / `ReceiveAsync` / desktop channel-watch（见 `inbox-message-bus-design.md` v1.2）
- 储备设计：`inbox-async-delegation-design.md` v0.20（异步委托全量）
- 业界印证：`docs/references/async-delegation-execution-model-survey.md`（dsh-superagent work-item 与本形态同构）

*由 Insighta 起草于 2026-12-28，元培拍板"跨会话协同先行、父子保持同步"。*
