# 异步委托执行模型调研：父不等子、完成主动通知

> 调研日期：2026-12-28。聚焦执行侧四问：派发形态 / 执行持有 / 完成感知 / 通知送达。已有消费侧调研见 cross-session-collaboration-survey.md §2 与附录 A，本文为增量。

## 1. OpenAI Codex：mailbox 控制面与完成通知的生命周期坑

**控制面**（source 级，置信度高）：root session 持有 agent registry，子代理 = 带 metadata/status/role/path/last task 的 thread。工具族：`spawn_agent` / `send_message`（`trigger_turn` 可选）/ `wait_agent` / `interrupt_agent` / 关闭子树。**`wait_agent` 是 mailbox-oriented**——消息或状态到达即返回，否则超时。

**派发形态**：`thread_manager.spawn_thread(config, source, initial_history)` + `agent_registry.register` + `send_initial_task`。`fork_mode`（none / all / last N）控制父历史继承量。**执行持有 = 同进程线程**：父进程退出则子线程消亡。

**完成通知**：`maybe_start_completion_watcher()` 等子完成后，经 `inject_user_message_without_turn()` 向父线程注入 model-visible contextual user message。

**两个关键坑**：

- **#14318 竞态**：通知不绑定原始父 turn——`inject_user_message_without_turn()` 只检查"当下是否有活跃 turn"。父已进入新 turn 时，通知变成新 turn 的 pending input（不打断、追加）。
- **t3code #16900 实测（最重要）**：native `spawn_agent` 的父 turn 结束后，子完成**不能唤醒 idle 父**——"parent stays idle until the user sends another message"。但 t3 的 `t3_thread_send`（消息通道）**能唤醒**：16:54:44 靠 send 唤醒、16:54:46 才收到 delegated-completion notification。t3code 的 workaround 是 PreToolUse hook 禁掉 `spawn_agent`、强制走 app-owned 的 `delegate_task`（能唤醒 idle 父）。

**启示**：「完成通知能否唤醒已结束 turn 的父」是各框架行为不一的关键设计点，Codex native 路径踩坑后靠 app-owned job 补。我们的模型天然规避：父 run 退出本就是终态，唤醒 = desktop spawn 新 run（新 turn 生命周期），不依赖旧进程的 turn 状态。

## 2. MiniMax Code：任务记录 / 交付确认 / lost 结算（官方博客 + 源码，置信度高）

**执行模型**：`createEmbeddedRuntimeHost()` 进程内 runtime，`LocalAgentHost` + `PiTurnRunner`（Pi 组件）驱动模型与工具循环；Session 跨 Turn 保存对话历史、会话配置与**任务关系**。

**后台任务记录**：独立 task ID、所属会话、父任务、状态、输出引用。状态机：`queued / running / stopping / succeeded / failed / canceled / lost`。TUI 按父子会话关系展示被委派的 Agent。

**交付确认（与我们登记表 notifyState 轴同构）**：
- `deliveredAt` 记录交付状态，**自动完成通知不将其设置为已消费**；
- 只有成功读取终态任务输出才记录消费候选；读 running 任务的进展不抑制后续完成通知；
- 主任务 turn 以 completed 结束并完成终态提交后，才确认候选已被消费——**读取后失败可再次收到提醒**；
- 消费确认可能失败（Turn 已提交）：记诊断，不回头改已提交 Turn——无跨组件原子事务。

**lost 结算**：runtime 重启后检查任务执行者，找不到有效执行者的任务结算为 `lost`，不再一直显示 running；主任务可依恢复的会话历史继续工作，但消失的执行进程需另行处理。

**启示**：①我们的登记表双轴（execution × notifyState）与 Ack 语义在 MiniMax 有逐条同构的先例（deliveredAt / 消费绑定 Turn 提交 / lost），设计经业界印证；②"读取后失败可再提醒"正是我们 Ack 抢跑保护 + pending→acked 直达语义的镜像；③lost 状态 = 我们 S4 孤儿对账的终态命名。

## 3. deepseek-harness（dsh-superagent-prototype）：work-item 常驻服务

**形态**：proactive coding agent for one repo（daemon 常驻），listen GitHub / 可选 Feishu → 允许名单内的请求开 work item → **独立 agent session + 独立 checkout 目录**执行 → 结果回原对话（如 PR）。web panel 列出需人工的项。

**核心原则**（官方口径）："The unit of work is a work item, not a chat turn"——工作单元是 work item 而非聊天轮次；agent 只在被请求或团队规则允许时行动，压低团队注意力成本。

**启示**：这是收件箱消费模式的极端形态——请求本身即 inbox 消息，常驻 daemon 是唯一执行者，发起方与执行方完全解耦。**与我们 P2 的 desktop 认领落盘任务（M-h via 文件契约）同构**：dispatch 区文件 = work item，desktop daemon = 认领者，resume run = 独立会话执行，完成信封 = 回原对话。

## 4. 执行形态光谱与我们 M-h / M-p 的对照

| 形态 | 代表 | 父退出后任务 | 完成通知能否唤醒 idle 父 |
|------|------|-------------|------------------------|
| 同进程线程 | Codex native spawn / MiniMax 进程内 runtime | ✗ 消亡 | ✗（Codex native 实测不能；注入仅限活跃 turn） |
| app-owned job | t3code `delegate_task` | 视 app 层 | ✓（实测唤醒） |
| 常驻 daemon / 宿主 | dsh-superagent、**我们 M-h** | ✓（daemon 生命周期） | ✓（daemon spawn resume = 新会话） |
| detached 执行进程 | **我们 M-p** | ✓（进程独立） | ✓（经信封落盘 + 下次唤醒/对账） |

## 5. 对我们设计的印证与行动项

1. **登记表双轴 + Ack 语义有业界逐条同构先例**（MiniMax deliveredAt / 消费绑定 Turn 提交 / lost）——设计不用改，命名可对齐（`lost` 比"孤儿"更准）。
2. **完成通知的生命周期绑定必须显式定义**（Codex #14318 的教训）：我们的双路径已定义——父活着走 follow-up 扫描（turn 收尾时机），父退出走 desktop 唤醒（新 run）。验收 §9②⑤ 就是防 Codex 这类坑。
3. **wait=true 的 mailbox-oriented 语义印证**（Codex wait_agent：消息/状态到达即返回否则超时）——与我们同步阻塞委托一致。
4. **desktop 认领 = dsh-superagent 同构**：文件契约派发在业界成立，P2 方向可放心推进。

## 来源

- Codex：github.com/openai/codex issues #14318 / #20543；caldalis.github.io/awesome-coding-agents 第 12 章；git.cafe/pingdotgg/t3code #16900；everpod.ai/guides/codex-subagents
- MiniMax：agent.minimax.cn/docs/techblog/minimax-code-harness.md（§4）
- dsh-superagent：github.com/deepseek-ai/dsh-superagent-prototype；dsh-plugin.org/plugins/jwangkun/dsh-superagent

*由 Insighta 调研整理于 2026-12-28（explorer 子代理通道故障，主代理直采）*
