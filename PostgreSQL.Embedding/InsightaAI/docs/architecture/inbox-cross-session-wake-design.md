# 跨会话协同（wake）：Phase 2 简化形态协议增补

> 2026-12-28 元培拍板：父子代理保持同步调用，Phase 2 从异步委托转向**跨会话协同**——会话 A 完成后发信封通知会话 B 接手，desktop 唤醒 B。异步委托全量设计（见 `inbox-async-delegation-design.md` v0.20，含登记表/M-p 执行进程/follow-up 扫描/对账矩阵）**保留为储备，不实施**。

## 1. 协议三要素（CLI 侧，本次落地）

**信封**：`InboxEnvelope.Delivery` 新增 `"wake"` 值（handoff 类型专用；Phase 1 只允许 `"passive"`）。语义 = 请宿主在空闲时 resume 目标会话。payload、校验、落盘路径与 passive 完全一致。

**工具**：`session_send` 加可选 `wake` 参数（boolean，默认 false）。false = passive（目标会话下次运行时读取，现行为零变化）；true = 信封带唤醒请求。发送前人工确认对话框区分文案（"Send this handoff with a wake request?" / "Send this passive handoff?"），返回值 `delivery` 字段如实反映。

**发送守卫**：`HandoffInbox.SendAsync` 白名单从仅 passive 放宽为 `passive | wake`。subagent 完成通知仍走 `NotifyParentAsync`（passive），不受影响。

## 2. 消费侧契约

**CLI 消费零改动**：resume 时 `ReceiveAsync` 读取全部 pending 信封，passive 与 wake 同路径——wake 只影响"何时开始读"，不影响"怎么读"。

**desktop 唤醒职责（另库实施）**：
1. channel-watch（Phase 1 已有）监听 `{target}/handoff/` 新信封文件；
2. 读到 `delivery == "wake"` 的信封 → 判定目标会话当前无活跃 run 且 desktop 空闲 → spawn `insighta run --session <target>`；
3. 忙则不动作——信封躺队列，目标会话下次被打开/resume 时自然消费（退化安全）；
4. desktop 不在场 → 同上，纯被动读取，无任何功能损失。

**去重与唤醒窗口约束**：
1. desktop 须记录已唤醒的 message id（至少进程内存级），避免同一信封重复唤醒；
2. **spawn 前必须复查信封是否仍 queued**——信封落盘到目标会话被唤醒之间存在竞态窗口：用户手动打开 B 会先消费信封，仅靠内存去重会在窗口期 spawn 一次空转 resume（无害但浪费），复查 queued 状态可消除；
3. 宿主重启后按信封的**已消费标志**判定。CLI 侧 ack 的落盘形态（desktop 侧消费时须匹配）：消费确认 = `{messageId}.json.receipt` 文件存在且 `Received: true`，且 queued 文件 `{messageId}.json` 已被改名（`.claim-*` / `.done` 为领取/完成标记）；**receipt 与改名两信号任一命中即视为已消费，不再唤醒**；
4. **watch 文件匹配模式**：`{target}/handoff/` 目录含 `.claim-*` / `.done` / `.receipt` 等 sibling 文件，desktop 的 watch 过滤必须只匹配 `{ULID}.json` 精确命名的新文件，禁止目录级"有新文件即唤醒"。

## 3. 能力边界（诚实声明）

- wake 是**尽力而为的唤醒请求**，不是投递保证：desktop 不在场/忙时，信封退化为被动读取——这与 passive 的兜底语义完全一致，不产生新的失败模式。
- 父子代理通信保持同步 delegate（Phase 1 形态）：preview + artifact 回查、审批、通知全走既有路径。
- 异步委托（wait=false）本期不做；若未来需要，可在本协议上加执行者模型（储备设计见 v0.20 文档 §3-§5）。

## 4. 验收对照（本期 CLI 侧）

| 项 | 验证 |
|----|------|
| wake 参数往返 | `HandoffInboxTests.Send_tool_wake_flips_envelope_delivery`：wake=true → 落盘 `delivery:"wake"` 且返回 JSON `delivery=="wake"`；默认 → `"passive"` |
| 被动语义零回归 | 既有 21 项 HandoffInboxTests 全绿；全量 1496 全绿 |
| 守卫边界 | `SendAsync_rejects_non_handoff_delivery`（非法 delivery ArgumentException 且不落盘）；ReadBool 报错路径 `Send_tool_reports_error_on_non_boolean_wake`；review 修复后被动 preview 恢复逐字节一致（wake 字段仅 wake=true 时出现） |

desktop 唤醒环节的实弹验证（watch → spawn resume → 消费）由 desktop 仓另行验收。

## 来源与关联

- Phase 1 设施：`session_send` / `HandoffInbox` / `ReceiveAsync` / desktop channel-watch（见 `inbox-message-bus-design.md` v1.2）
- 储备设计：`inbox-async-delegation-design.md` v0.20（异步委托全量）
- 业界印证：`docs/references/async-delegation-execution-model-survey.md`（dsh-superagent work-item 与本形态同构）

*由 Insighta 起草于 2026-12-28，元培拍板"跨会话协同先行、父子保持同步"。*
