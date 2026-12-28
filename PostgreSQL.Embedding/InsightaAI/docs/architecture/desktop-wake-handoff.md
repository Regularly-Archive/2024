# desktop wake 接力交接（Phase 2 · 跨会话协同）

> 2026-12-28。CLI 侧已实现并过 pi review（approve），本文是 desktop 仓的实施任务书。协议规范见本仓 `inbox-cross-session-wake-design.md`（一页纸），工程事实以本文为准。
>
> **术语迁移（2026-12-28）**：投递档位 `wake` 更名 **`active`**（与 `passive` 对仗）。CLI 写侧只产出 `"active"`；`session_send` 参数名同步改为 `active`（旧名 `wake` 作为别名仍被 CLI 接受）。desktop 判定 `delivery == "active"`，**必须兼容读存量 `"wake"`**——迁移前落盘的信封仍可能是旧值。

## 0. 一句话

会话 A 通过 `session_send(active=true)` 往会话 B 的收件箱发信封；**desktop 唯一要做的新环节**：watch 到 active 信封 → 目标会话闲时 spawn resume → B 读信封接手。CLI 侧（发信封、消费信封、会话锁）全部现成，无需 desktop 参与。

## 1. desktop 需要实现的（按序）

1. **watch 扩展**：在现有 channel-watch 基础上监听 `{inboxRoot}/{targetSessionId}/handoff/` 目录新建事件。
2. **文件匹配模式（硬约束）**：只匹配 `{ULID}.json` 精确命名的新文件——该目录含 `.claim-*` / `.done` / `.receipt` 等 sibling，禁止目录级"有新文件即处理"。
3. **active 判定**：读信封 JSON 顶层 `delivery` 字段，`== "active"` 触发；历史值 `"wake"`（术语迁移前落盘的信封）**等同触发**——两个值都要认；`"passive"`（及未来其他值）一律不触发，passive 信封靠目标会话下次运行时被动读取。
4. **spawn 前复查**：确认该信封仍处于 queued 状态（未被消费，见 §2）。信封落盘 → watch 触发之间有竞态窗口：用户手动打开 B 会先消费信封，不复查会 spawn 一次空转 resume。
5. **闲时 spawn**：复用 desktop 现有 spawn run 机制执行 `insighta run --session <targetSessionId>`；spawn 遵守既有 stdin EOF 契约（`RedirectStandardInput=true` + Start 后 Close + stderr 排空）。
6. **去重**：内存级记录已唤醒 message id（进程生命周期足够）；desktop 重启后按 §2 已消费信号判定，已消费的信封不再唤醒。
7. **面板呈现**：被唤醒会话的 run 事件流走现有渲染管线（spawn 的 run 本来就归 desktop 消费事件）。

## 2. 已消费信号（判定信封是否被读走）

任一命中即视为已消费、不再唤醒：

- `{messageId}.json.receipt` 文件存在且 `Received: true`（Phase 1 的两阶段收据）；
- 或 `{messageId}.json` 原文件已消失/改名（消费流程会把它改成 `.claim-*` 领取锁、完成后 `.done`）。

## 3. 忙闲判定（首版建议）

同一目标会话当前无 desktop 管理的活跃 run 进程 = 闲。更精细的队列/优先级本期不做——active 信封忙时躺队列（目标会话下次被打开时被动消费）本来就是安全兜底，不产生新的失败模式。

## 4. 实弹验收场景

| # | 场景 | 期望 |
|---|------|------|
| 1 | A 发 active 信封给 B，desktop 闲 | desktop spawn resume B，B 消费信封接手 |
| 2 | desktop 忙时信封到达，随后用户手动打开 B | 信封被读走；desktop 之后不再唤醒（已消费信号命中） |
| 3 | desktop 重启后仍有未消费 active 信封（含迁移期旧值 `"wake"`） | 重启后的 watch 周期内可触发 |
| 4 | passive 信封到达 | 不触发唤醒 |
| 5 | A 发完信封后 A 的 run 退出 | 不影响 B 唤醒（A 是单次无状态协议，B 消费不依赖 A 进程） |
| 6 | 同一信封重复触发防护 | 去重生效，B 只被唤醒一次 |

## 5. 关联文档（本仓）

- 协议规范：`docs/architecture/inbox-cross-session-wake-design.md`
- 信封格式：`docs/architecture/inbox-message-bus-design.md` v1.2（`handoff.v1` schema）
- 异步委托储备（本期不做）：`docs/architecture/inbox-async-delegation-design.md` v0.20
- 业界对照：`docs/references/async-delegation-execution-model-survey.md`

*由 Insighta 整理于 2026-12-28。CLI 侧实现基线：`feat/inbox-active-passive` 分支（基于 `feat/inbox-terminal-state-gc` @ `8d6676b`）：active 参数 + Delivery=active（读兼容存量 wake）+ 守卫放宽 + HandoffInboxTests 25 项 / Cli.Tests 全量 357 绿。*
