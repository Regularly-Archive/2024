# Windows 被动 handoff

第一阶段交付的消息由目标主会话在下一次普通 `insighta run --session` 中接收。当前实现适用于 Windows 上的 CLI，以及由 Desktop 发起的同一内核 resume。每次最多接收四封，剩余信封在后续 resume 继续处理。

## 发送与查看

```powershell
insighta sessions list
insighta inbox send --from SOURCE_ID --to TARGET_ID --summary "请继续验证迁移" --ref "D:\work\handoff.md"
insighta inbox list --session TARGET_ID
insighta run --session TARGET_ID --permission-policy full-access "查看收件箱中的工作移交"
```

最后一条示例适用于已选择 FullAccess 的直接 CLI 调用。Desktop 仍通过正常的 IPC 通道恢复会话并沿用其审批设置。模型也可以在具备确认通道的普通 run 或 chat 中调用 `session_send`，人确认目标和内容后才发布。可选的 `--id` 用于在结果不明时使用原消息 id 重试。

委派条目支持 `"notify_parent": true`。现有委派结束后，宿主向调用者的主会话排入一条被动完成通知，包含状态与 invocationId。结果正文继续通过委派结果返回。通知将在父会话下一次普通 run 中送达。

## 准入与恢复

总线文件位于 `~/.insighta/inbox/`。字段上限为正文 8 KiB、整封 64 KiB、每个 endpoint 32 条未结束消息。可选的 `config.json` 从可信本地宿主读取。

```json
{
  "version": 1,
  "enabled": { "handoff": true, "subagent": true },
  "inbound": { "0123456789ab": { "handoff": "ask", "subagent": "allow" } }
}
```

`allow` 可在 resume 时写入历史，`ask` 保留文件等待处理，`refuse` 转入失败审计。关闭类型后暂停其新消费。**缺省行为（2026-12-16 元培追认 R-2）**：config.json 缺省或某 endpoint+type 未配置时按 `allow` 处理；config 损坏或 `version` 未知时降级为 `ask`（宁可重问）。**会话写锁语义（R-4）**：同一会话的 inbox 锁同时只允许一个 chat/run 实例持有，第二实例 resume 该会话将失败退出（chat 报错返回，run 走优雅 failed 事件）；锁随进程退出由内核释放，无残留。**消费范围**：仅显式 `--session` 的 run 注入新信封；chat 与 continue-last 只对账（补收据确认）不注入。`inbox list` 只输出类型和 id，即使消息还在待批状态也不会展开内容。

发送在固定协调文件的 Windows 字节锁内完成全域去重检查，然后发布同目录临时文件。接收使用会话写锁和逐 id 锁，按单信封保存投递意图、原子追加 `SystemInjection` 记录、提交收据并标记 `done`。恢复时若收据尚未提交，先查同一个 `Message.Id`。已有记录只补确认，未写入的意图在下次允许消费时复用该 id。历史读取出错时保留待对账状态。

第一阶段沿用同步 `delegate`。桌面未读徽标、自动唤醒、运行中的 stop 排空、Held 审批 UI、后台委派与终态定期归档属于后续接入。可通过 `inbox list` 观察本阶段的待处理状态。
