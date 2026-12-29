# Handoff：记忆审计发现与接续工作（2026-12-29）

> 发起：Insighta 会话 f95284a304c1（元培指令）→ 接手：会话 89e210e979e2
> 背景：元培要求"结合最近的代码变更，检查记忆是否需要修正"。审计已完成，记忆修正已落地，剩余两项接续工作在此交接。

## 一、审计范围与结论

对照分支 `refactor/inbox-protocol-cleanup`（HEAD `3fc1c41`，2026-12-29 上午）的最近提交（a3d3859 之后 6 个：bffb468 / 72dd9f4 / 8d6676b / 9bd74ba / 3fc1c41 等），发现 **5 条长期记忆过时，已全部原地更新**（update_memory，未新建条目）：

| 记忆 ID | 原状态 | 修正后 |
|---|---|---|
| b70dd59d9ffe | "Phase 2 wake 已提交，desktop 待实施，CLI --wake Nit 遗留" | 补齐后续 5 提交；**术语已改名 active/passive**（wake 仅为读侧别名）；desktop 侧 watch→spawn resume 已由会话 4be09d28332d 完成并端到端实弹验证；遗留改为 `--active` |
| d82b4ddc281a | "调研收官，下一步起草正式设计文档" | 设计文档已落地（inbox-cross-session-wake-design.md）并随实施演进 |
| 6d71eb13150a | "inbox 雏形，未来做成自动唤醒" | 自动唤醒已成现实；手动放文件改为兜底，主通道是 session_send |
| fc673e236f59 | "desktop 触发机制评估，缺口清单" | 缺口全部随协议实施关闭；ChannelWatcher 复用与 runs map 空闲钩子两条判断被采纳 |
| 254bb10abd42 | "需求信号，未来回收" | 需求已实现，保留作溯源 |

**无需修正**：redactor 词边界（9473535）、usage sources 命令（6383378）、chat user_id（1c74eda）、session memory throttling 报告（ffce613）——均无对应既有记忆条目。

## 二、关键事实速览（避免接手会话重查）

- **术语**：delivery 词汇 = `active` / `passive`，`DeliveryActiveAlias = "wake"`（InboxEnvelope.cs:27-28）；session_send 参数 `active`，wake 是读侧别名（SessionSendTool.cs:58）。旧对话/文档中的 "wake" 一律读作 active。
- **审批**：session_send 审批已走权限门（TerminalPermissionHook / IpcPermissionHook），首次询问 + allowAlways 会话持久化 + FullAccess 直通；ApprovalGateConsistencyTests 锁定其不在豁免档。原工具内 ask 已移除。
- **GC**：.done 消费后收缩为零字节墓碑；.receipt 确认进历史后删除；failed/dead/malformed 保留；锁槽 + LockFileEx 字节范围锁是刻意 crash-safe 设计，保留。
- **集中化**：InboxFileName 是磁盘队列协议名单一事实源（16 调用点）；UlidGenerator（Crockford Base32, 26 字符）独立提取。pi-coder review approve（0 Major，2 Minor 修）；实弹跨会话回归 send→queue→resume injection→reply→tombstone GC；全量 1499 绿。
- **验证基线**：HandoffInboxTests 27/27，Cli.Tests 360/360。

## 三、接手任务

### 任务 1：AGENTS.md 补 inbox 条目（已获元培同意方向）

AGENTS.md「最新架构变更」最新条目停在 2026-12-14，整条 inbox 线空白。需补一节，建议覆盖：
- 需求起点（2026-12-10，元培"人工转达"痛点）→ 调研（survey.md §4.9/4.10/4.11 三态门）→ Phase 2（a3d3859）→ 后续 5 提交演进
- 术语 active/passive（wake 历史名）、审批权限门化、tombstone GC、InboxFileName 集中化
- 遗留：CLI `inbox send --active` 命令面参数
- 设计文档指针：`docs/architecture/inbox-cross-session-wake-design.md`、`docs/references/cross-session-collaboration-survey.md`

注意：AGENTS.md 是共同维护文件，按分支纪律应在新分支或当前分支顺带完成，提交需元培明确指令。

### 任务 2：inbox 线合并（需元培指令）

`a3d3859..3fc1c41` 整条线在 `refactor/inbox-protocol-cleanup`，**尚未合入 `research/desktop-ui`**（其 tip 为 9473535）。合并属分支操作，等元培明确指令后执行（--no-ff 惯例）。

## 四、协作提示

- 元培沟通偏好：直接说事，不讨好；涉及逻辑/分支操作先问再做。
- 本次交接本身走的就是 session_send active 投递——机制第一次真实用于我们的工作交接。
