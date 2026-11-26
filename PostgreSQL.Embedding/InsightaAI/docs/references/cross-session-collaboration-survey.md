# 跨会话协同与会话唤醒机制调研

> 状态：调研方向文档（2026-11-16，元培与 Insighta 桌面侧会话讨论定稿）。供后期立项参考，**不是施工 handoff**。2026-11-26 补录 §4.8（纵向 delegate 后台化与完成通知，元培与 Insighta CLI 侧会话讨论）。
> 范围：同一项目下对等会话之间的横向协作——一个会话唤起另一个会话并移交工作。与纵向委派（delegate/batch-delegate，见 [percho-subagent-analysis.md](percho-subagent-analysis.md)）、纵向状态通道（desktop `docs/subagent-live-status-handoff.md`）正交互补。
> 证据纪律：所有「现状」结论均于 2026-11-16 经 desktop fork 代码核实，引用带 file:line；网络来源均附链接。§4 方案为讨论稿，决策点见 §5。

## 0. 背景与目标

实际工作流（目前纯手动）：

1. 在会话 A（如 desktop Insighta 会话）做分析/探索，产出 handoff 文档；
2. **人**切到会话 B（如 CLI 主库实现会话），敲一句「读这个文档，照着做」；
3. B 干完，人查看结果，再回 A 继续。

CLI 主库忙碌时尤其频繁。目标：**把第 2 步自动化**——A 能直接唤起 B 移交工作；B 完成后有完成通知闭环（回 A 或回人）。

非目标（现阶段不做）：并行团队编排（共享任务列表）、跨机器协作、嵌套 spawn。

## 1. Insighta 现状基础（已核实）

### 1.1 执行模型：每轮 spawn

- 每轮对话 = desktop spawn 一个 `insighta run --permission-policy ... --task-file <tmp> [--session <id>]` 进程，跑完一轮退出（desktop `packages/backend/src/insighta/agent-host.ts:7-13`）。
- 会话续聊靠 `--session` resume；**会话的本体是磁盘记录，不是常驻进程**（`bridge.ts:5-6,121`）。
- bridge 是常驻层：sessionId→run 映射、pendingPermissions/pendingAsks、事件翻译分发（`bridge.ts:78-94`）。
- stdin 目前只走 permission.response / ask.response（`agent-host.ts:9`）——向活跃轮注入消息（steer）需要扩展该契约。

推论：**没有常驻 agent 循环可供「注入」，唤醒 = 替目标会话 spawn 一个 resume run**。常驻调度器只能住在 desktop bridge（或未来的独立 daemon）。

### 1.2 会话记录契约

`insighta sessions list --json` 投影 SessionJsonItem（desktop `session-catalog.ts:27-39`，CLI 侧测试锁定）：

```
id / title / model / provider / thinkingLevel / workDir / projectId / messageCount / createdAt / updatedAt
```

- **没有任何状态字段**；无 label、无任务摘要。
- 数据通道纪律：桌面不直读 `~/.insighta/sessions/sessions.jsonl`，CLI 契约为唯一事实源 → 加字段 = 主库契约变更 + 桌面映射跟进（与 IPC「四处同步」同性质）。

### 1.3 fork 已有资产：channel-watch（pi 后端）

位置：desktop `packages/backend/src/tools/channel-watch/`（9 文件）。文件总线式跨会话协作扩展，**设计资产内核无关，可直接复用**：

- 目录协议 `.local/agent-work/{channel,spec,plan}` + gitignore 精确追加（`init.ts`）
- 四工具：channel_subscribe / unsubscribe / post / list（`tools.ts`）
- MESSAGES.md 只增不删消息日志，条目 `## 时间戳 · sessionId前8位 [· CLOSED]`；closed=true 为终态信号，订阅方查收后退订（`post.ts`）
- fs.watch recursive 首选，失败降级 5s mtime+size 轮询（降级总成功）；3s 防抖；仅 `<topic>/MESSAGES.md` 触发唤醒，其余频道文件静默（`watcher.ts`、`extension.ts`）
- **防环四层**（`guard.ts`）：自写抑制（10s 窗口，write/edit 钩子 + post 手动标记）/ sha256[:16] hash 去重 / 防抖 / 乒乓上限（10 分钟窗口 ≥6 次唤醒且无真人介入 → 暂停该频道，重新订阅恢复）
- 唤醒 = 固定一行文案**不携带消息内容**，模型醒后自己读文件；sendUserMessage followUp（流式中排队、空闲立即）
- 订阅 + 游标持久化，session_start 离线对账补投；有订阅的会话不被自动 GC（desktop `session-gc.ts:89`）
- trusted 门 + 用户级总开关 channelWatchEnabled（默认开，关 = 零副作用）

### 1.4 与进行中的纵向工作的关系

desktop `docs/subagent-live-status-handoff.md`（P1 终态点亮 / P2 实时态 + 回放恢复）解决父子委派的纵向状态可见性；本文档解决对等会话的横向移交。两者正交且可组合；该 handoff 的「Details 落盘」缺口与本方案的记录扩展属同类工作。

## 2. 六家机制调研

### 2.1 Claude Code：跨会话消息 + agent teams

**跨会话消息**（v2.1.224+ 默认开启；原生 Windows v2.1.234+）——与本方案场景最贴近：

- `ListAgents` 发现本机活会话 + `SendMessage` 发送；用户可 `@会话名` typeahead 亲自指定目标（只列活着的会话，liveness 过滤缩小候选）。
- **消息永远是文本，绝不是发送方的历史或文件**；@文件提及不附内容，接收方用自己的工具、自己的权限打开。
- 投递语义：活跃轮 → 工具调用间隙读消息；空闲 → **自动开新轮**。
- 接收方准入三态：**Delivered / Held（人批准后才投递）/ Refused**。
- 尺寸上限 + 收件箱突发限流；symlink 等安全检查；超限在发送端即拒。
- 权限边界 per-session；明确指示「禁止让别的会话做自己在当前会话被拒绝的事」（防权限洗白）。
- 可订阅对端「空闲/退出时通知一次」；跨机器经 Remote Control / 云会话。
- 来源：[cross-session-messaging](https://code.claude.com/docs/en/cross-session-messaging)

**agent teams**（实验性，`CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS=1`）：

- lead + teammates，各自独立上下文；共享任务列表 `~/.claude/tasks/{team}/`（文件锁防重复认领）；文件收件箱 `~/.claude/teams/{team}/inboxes/{agent}.json`；SendMessage 直连互发。
- Hooks：TeammateIdle / TaskCreated / TaskCompleted 可做质量门。
- 每会话一个 team、不可嵌套；session 恢复/关闭行为有已知限制。
- 官方定位：顺序任务/同文件编辑用单会话或 subagent；teams 适合并行探索、互相挑战。token 成本显著更高。
- 来源：[agent-teams](https://code.claude.com/docs/en/agent-teams)

### 2.2 Codex：Multi-Agent V2

- `spawn_agent` / `send_message` / `followup_task`；agent_type + bounded fork；turn_context 校验 role/model/effort/permission。
- 自定义角色 `.codex/agents/` 或 `~/.codex/agents/`；`[agents]` max_threads / max_depth / job_max_runtime_seconds 限额。
- V1：扁平 ID + fork_context 开关 + 每 agent 独立 git worktree。
- **反面教材**：PR #26210 将 agent 间 prompt 加密（Sol/Terra 模型），本地日志只剩 encrypted_content，社区批评不可审计 → Insighta 应坚持消息明文落盘。
- 社区 workaround（与本场景高度相关）：不 spawn 子会话，而是**写 brief 文件 + 开独立 CLI 会话盯着它**——「独立会话只从 brief 开始，别的什么都没有」，上下文隔离反而提升评审质量。
- 来源：[社区帖](https://community.openai.com/t/codex-cli-can-no-longer-spawn-subagents-with-specific-models-or-reasoning/1386290)、[加密争议](https://www.developersdigest.tech/blog/codex-encrypts-multi-agent-prompts)、[queue/worker 讨论](https://github.com/openai/codex/discussions/3898)

### 2.3 opencode：会话即 API 资源

- `opencode serve` HTTP API：`POST /session/:id/message` 可编程驱动任意会话——唤醒原语直接暴露为 API，外部编排最自由。
- task 工具 spawn 子会话（parentID 树），resume_task 按 task_id 续聊；@general 调用内置 subagent。
- 来源：[server](https://opencode.ai/docs/server/)、[agents](https://opencode.ai/docs/agents/)

### 2.4 OpenClaw：常驻 Gateway + 会话工具

- Gateway 常驻 daemon；多 agent 隔离（每 agent 独立 workspace / agentDir / SQLite），bindings 路由渠道账号。
- `sessions_list`（带 **preview 最近消息预览**）/ `sessions_history` / `sessions_send` / `sessions_spawn` / `sessions_yield`（结束当前轮等子结果）。
- sessions_send：sessionKey / **label** / agentId 寻址；可等回复；`timeoutSeconds:0` = fire-and-forget 入队即返。
- 目标处置两态：**queued（开新轮）/ steered（注入活跃轮）**；回复环上限约 5 轮。
- 每 agent 队列模式 collect / debounce / cap / drop；崩溃恢复（registry 落盘，重启续 pending 通告）；spawnedBy 写一次防收养；禁止 subagent 递归。
- 来源：[session-tool](https://docs.openclaw.ai/concepts/session-tool)、[multi-agent](https://docs.openclaw.ai/concepts/multi-agent)、[queue](https://docs.openclaw.ai/concepts/queue)

### 2.5 Hermes（NousResearch）：委派 + 独立会话通知注入

- `delegate_task`：隔离子 agent（独立 terminal session，继承工具集不可加宽），MAX_DEPTH=2、3 并发；leaf 子禁 delegate/memory/send_message 等；orchestrator 角色可再委派（opt-in）。
- 顶层模型调用自动后台化：立即返回 handle，完成后结果作为新消息贴回。
- `steer_subagent`：迭代边界注入文本（追加到最后一个 tool result），**绝不切断在途工具调用**；gateway RPC `subagent.steer`。
- **社区零代码模式**（issue #23060）：`terminal(background=true)` 起独立 `hermes chat -q` 会话 + `notify_on_complete=true` → 进程完成时 stdout 作为系统消息注入父会话下一轮。fire-and-forget、父轮中断后仍存活、每任务可选 model/provider——「手动 handoff」工作流的半自动版。
- 已知缺口：子间不能互通信、无崩溃恢复、无依赖感知；社区在要持久「员工」层（issue #344）与跨机器 handover（issue #132061）。
- 来源：[#23060](https://github.com/NousResearch/hermes-agent/issues/23060)、[delegation 文档](https://github.com/NousResearch/hermes-agent/blob/main/website/docs/user-guide/features/delegation.md)、[#344](https://github.com/NousResearch/hermes-agent/issues/344)

### 2.6 deepseek-harness：一切皆插件 + superagent 原型

- dsh：Cordis 基座的「everything is a plugin」harness（TypeScript，developer preview，快速迭代）。
- dsh-superagent-prototype：watcher 插件（GitHub/飞书）→ work item → **独立会话 + 独立目录**干活 → 回原对话交 PR；web panel 展示「哪些事需要人」。
- worker 预设刻意精简：无追问 / 无 plan mode / 无 web fetch / 无子代理；shell >5s 自动转后台，保证 worker 中途能收新指令。
- 注意力哲学：「尽量少占人的注意力，尽量多给价值」——只在被请求或团队写好的规则允许时行动；只在需要人行动或结果可用时开口。
- 编号文档（000-philosophy / 001-domain / 002-authorization / 003-execution / 007-architecture）值得精读。
- 来源：[deepseek-harness](https://github.com/deepseek-ai/deepseek-harness)、[dsh-superagent-prototype](https://github.com/deepseek-ai/dsh-superagent-prototype)

### 2.7 对比表

| 家 | 机制 | 寻址 | 唤醒语义 | 防环/限额 |
|---|---|---|---|---|
| Claude Code | 跨会话消息（默认开）+ teams（实验） | ListAgents + @会话名 | 活跃轮间隙读 / 空闲开新轮 | 尺寸上限 + 突发限流 + Held 准入 |
| Codex | Multi-Agent V2 三工具 | agent_type + 父子线程 | spawn 新线程，结果回父 | max_threads/depth/runtime |
| opencode | HTTP API + task 子会话 | session ID（可编程） | API 直接驱动 | 外部编排自理 |
| OpenClaw | Gateway + sessions_* | sessionKey/label/agentId | queued / steered | 回复环 ≤5 + 队列模式 |
| Hermes | delegate_task + 独立会话注入 | subagent_id / 独立进程 | 完成注入下一轮 / steer 迭代边界 | depth 2 + 3 并发 |
| dsh | watcher 插件 → work item | 工作流自带来源去向 | 事件 → 独立会话 → 回原处 | worker 精简预设 |

## 3. 收敛设计原则（七条不变量）

不同团队独立演化出的共同结论，即「百家之长」的实质：

1. **消息 = 文本 + 指针，绝不搬上下文**（Claude 明文规定；Codex 社区 brief 隔离；percho 唤醒行不含本体）→ handoff 文档留在磁盘，消息只带路径 + 摘要。
2. **唤醒语义两态**：空闲 → 开新轮；活跃 → 排队等轮结束或迭代边界注入。没有一家切断在途工具调用。
3. **接收方准入控制**：Held/Refused（Claude）、trusted 门 + 总开关（percho）、队列模式（OpenClaw）；权限边界 per-session，防洗白。
4. **防环是标配**：尺寸上限 + 突发限流（Claude）、回复环 ≤5（OpenClaw）、四层防环（percho）、depth/runtime 限额（Codex/Hermes）。
5. **完成通知闭环**：回信地址随消息携带（Hermes notify_on_complete、OpenClaw 回复环、dsh 回原对话）——回程零发现成本。
6. **明文可审计**：Codex 加密是反面教材；消息落盘可读既是调试面也是信任面。
7. **文件总线 vs RPC 混合**：文件 = 持久 / 离线补投 / 跨进程跨后端；RPC = 即时但依赖常驻层。文件做事实源，常驻层做即时投递。

## 4. Insighta 方案设计（讨论稿）

### 4.1 核心：桌面当传话员

直白版：会话还是「磁盘记录 + 按需 spawn 进程」，桌面多一个传话员职责——收到捎话，看目标忙不忙，不忙就替它 spawn 一个 resume run，把消息当 task 喂进去；忙就排队。**做的事和人手动切会话敲消息一模一样。**

- 新工具 `session_list`（电话簿）/ `session_send`（捎话）。
- session_list 数据面 = CLI 目录（静态元数据）+ bridge runs map（liveness）拼接。纯 C# 内核工具给不出 running/idle → 做成 bridge 注入的宿主工具，或 C# 工具经 RPC 向 bridge 查活化状态。
- 消息体 = handoff 文档路径 + 几行摘要 + **回信句柄**。
- 完成通知沿回信句柄路由（回发送会话或回人），接收方不需要再查电话簿。

### 4.2 状态三层分离

| 层 | 内容 | 住哪 | 谁写 |
|---|---|---|---|
| 运行态 | running / idle / awaiting-input | bridge 内存，**不落盘** | 没人写——是观测不是记录 |
| 生命周期 + 语义 | lifecycle（active/closed/archived）/ label / doing | session record（CLI 契约扩展） | CLI 内核 |
| 协作态 | 订阅 / 收件箱 / 游标 / 回信句柄 | `.local/agent-work/` 文件总线 | 协作机制自己 |

- **运行态绝不能落盘**：进程崩溃 → 记录永远撒谎。每轮 spawn 模型下「running = bridge 手里有活进程」是唯一判据；desktop 重启后 runs map 为空 → 全部 idle，构造上正确。
- awaiting-input（卡在权限/ask）必须与 running 区分：唤醒消息应排队而非 spawn；判据 = bridge 的 pendingPermissions/pendingAsks。
- 记录扩展是主库契约工作（SessionJsonItem 测试锁定），字段形状与落地时机见 §5。
- 协作态不进核心记录：保持「功能关闭 = 零副作用」纪律。

### 4.3 寻址：去程要发现，回程绝不要

四种范式：按身份（Claude 语义列表 + 重名问人）/ 按标签（OpenClaw label）/ 按主题（percho 频道）/ 按工作流（dsh work item 自带去向）。

分层落地（MVP → P2）：

1. **语义电话簿**：title + 最近消息预览 + updatedAt + 忙闲。
2. **发前确认**：模型提议目标 + 消息，人批准。误路由代价 = 一次错误的无人值守 run（token + 可能改错代码），问一句代价 ≈ 0。
3. **标签加速**：常驻会话起外号（如「主库实现」），`session_send({label})` 直达，跳过歧义。
4. **主题频道**：高频接力退化为 pub/sub——接收方订阅频道，发送方 post 完就走（P2）。

UI 捷径：composer `@会话名` typeahead 或「移交到…」选择器——人选目标、模型写内容（Claude 同款）。

### 4.4 title 过时问题：名字管认识，动态管判断

- title 是名字不是状态；**任何总结字段都会过时**（doing 也只新鲜到最后一轮）。追「永远准确的摘要」是必输的仗。
- 不维护总结，用天然新鲜的原料：最近几条用户消息预览（OpenClaw 同款）、updatedAt、（可选）最近碰过的文件——编码会话的极强信号。
- 「继续/好的」噪音：预览取多条 + 文件信号 + 时间组合判断。
- P2 自报状态：模型轮结束顺手写一句「本轮在做什么」（无额外调用），是预览的补充不是替代。
- 兜底：发前确认让过时信息的代价是「提议错被纠正」，不是「投递错」。系统允许猜错，只要猜错代价是一句话。

### 4.5 安全阀

- 发前确认（Held 语义；是否默认开见 §5）。
- 唤醒 run 的 `--permission-policy`：沿用会话存档档位 vs 强制保守档（§5 决策；与 permission-policy 迁移相交）。
- 防乒乓：复用 percho LoopGuard（内核无关）+ 消息尺寸上限。
- **投递瞬间对目录再验目标**（list 与 send 之间记录可能变质）。
- 无人值守 run 的 ask_user/权限请求照常浮出 UI，不静默自动批准。

### 4.6 端到端示例

1. 人：「分析完了，写个 handoff 交给主库那边。」
2. A 调 session_list → 按预览匹配出「主库实现」（idle，10 分钟前活跃）。
3. A 提议目标 + 消息（文档路径 + 摘要 + 回信句柄）→ 人确认。
4. bridge 排队/唤醒：目标空闲即 spawn resume run，消息经 --task-file 传入。
5. B 完成 → 完成通知沿回信句柄回 A（或通知人）。

### 4.7 迁移期红利

收件箱走文件协议 → pi 后端 channel-watch 与 Insighta 新机制可共享目录格式，**新旧后端会话在迁移期即可互相 handoff**（各自 watcher/guard 独立，对端写入是合法外部变更，零额外协议）。

### 4.8 纵向 delegate 的后台化与完成通知（2026-11-26 补录）

与横向 handoff（§4.1-4.7）同族但更简单的一条线：delegate 家族（纵向委派，见 §8 关联文档）获得 background 变体——父会话把子代理派到后台后继续自己的事，子完成后**主动通知**父会话。2026-11-26 元培与 Insighta CLI 侧会话讨论，起于 pi 交叉 review 的实战收尾。

**为什么不需要传话员**：横向场景（§4.1）必须靠桌面 bridge，因为 A 唤起 B 时 A 的进程早已退出、双方无进程关系，只能由常驻层代劳。纵向场景不同——父 run 进程本身就 spawn 了子进程，天然掌握孩子生命周期，**父会话自己就是宿主**。desktop 只在"父进程也退出了"的场景才需要补位（即 §4.7 迁移期红利的适用边界）。

**Payload 已经存在**：`SubagentInvocationResult` 已携带 childSessionId / SessionReference / artifactsDir / TokenUsage；passthrough 协议的 invocationId 可作 correlation 键。缺的只是"送达"环节。

**机制要点**：

- 信箱：`sessions/{父sessionId}/inbox/{invocationId}.json`，后台 runner 完成时落一条（status / result 预览 / artifact 引用 / childSessionId）。符合 Insighta storage-first 基因（todos.json 直读、LAN observer 同族）：持久、离线不丢、desktop 可直读展示。
- 排空时机：AgentLoop 的 turn 边界（不中断在途工具调用——七条不变量第 2 条）。busy 时排队，resume 时提示未读报告；父进程死了信箱留着，resume 补读，无需 liveness 管理。
- 形态：新增事件类而非伪装用户消息（来源是系统不是人），注入走完整管线（脱敏、持久化、correlation 回链）。
- 引擎无关：Insighta 子代理与 pi 派发（pi 侧本就缺 followUp，后台化顺带补齐 fire-and-forget）都可后台化。

**哲学门（与 §5 决策 #2 同族）**：idle 状态下完成通知能否**主动触发新 turn**——允许则 agent 有了自主行动链（用户离场后自主接力），这是 Phase 2"自我监控"与 Phase 3 的边界；v1 建议先做被动可见 + turn 边界排队，idle 自动唤醒做成独立开关单独拍板。

**体量估计**：比横向 MVP（§6）小一档——寻址（agent_id）、payload（SubagentInvocationResult）、静态预授权（profile）全部现成，增量只有信箱协议 + delegate background 变体 + turn 边界排空。2026-11-09 子代理路线定稿时把 background 委派变体放进不做清单（"`run --profile` 协议在，按需启用"），本次讨论即"需求已到"。

## 5. 决策清单（待元培拍板）

1. **唤醒 run 权限档位**：沿用会话存档档位 / 强制保守档 / 按消息声明？
2. **发前确认（Held 模式）是否默认开**；何时放开自主发送？
3. **完成通知去向**：发送会话 / 仅人 / 两者？
4. **记录扩展契约**：lifecycle / label / doing 字段形状，CLI 投影变更与桌面映射的时机。
5. **MVP 范围确认**：零记录改动起步（title + 预览 + updatedAt + bridge liveness + 人确认）。
6. **纵向后台化快车道**（§4.8）：delegate background 变体是否先于横向 MVP 落地，作为纵向完成通知的独立切片？
7. **idle 自动唤醒**（§4.8 哲学门）：完成通知触发新 turn 的开关语义与默认值（v1 建议默认关，被动可见起步）。

## 6. 分期建议

- **纵向后台化切片（候选先行，§4.8）**：delegate background 变体 + sessions/{id}/inbox 信箱 + turn 边界排空 + resume 未读提示。零桌面依赖，纯 CLI 内核 + 现有 invocation 资产。
- **MVP（单向 handoff 唤醒）**：session_list / session_send + bridge 调度 + 文件收件箱 + LoopGuard + 发前确认 + 完成通知给人。
- **P2**：label/doing 记录扩展、自报状态、steer（stdin 契约扩展）、主题频道、双向自主消息（Held 跑顺后放开）。
- **明确不做**：共享任务列表 / teams 编排、嵌套 spawn、agent 间通信加密、跨机器（暂）。

## 7. 扩展线索（后续调研方向）

- **A2A（Agent2Agent）协议**：Google 发起、Linux Foundation 治理、150+ 组织参与；与 MCP 互补（A2A = agent 间通信，MCP = agent 连工具）。若 Insighta 未来跨进程/跨机器，评估对齐其 Agent Card / 发现 / 消息模型。[Linux Foundation 公告](https://www.linuxfoundation.org/press/a2a-protocol-surpasses-150-organizations-lands-in-major-cloud-platforms-and-sees-enterprise-production-use-in-first-year)
- **Claude Code hooks**（TeammateIdle/TaskCreated/TaskCompleted）：生命周期事件做质量门的自动化面。
- **dsh 编号文档精读**：002-authorization（无人值守 run 的授权模型）、003-execution（router/worker 分工）。
- **OpenClaw 队列模式**（collect/debounce/cap/drop）：唤醒队列的合并策略参考。
- **Hermes issue #132061（跨机器 handover）、#344（持久员工层）**：会话迁移与持久角色问题域。
- **Codex discussion #3898（queue/worker 编排）**：planner JSONL 任务 schema（id/role/cwd/message/context_files/deps）可参考用于 handoff 文档结构化。

## 8. 关联文档

- [percho-subagent-analysis.md](percho-subagent-analysis.md)（纵向委派分析）
- [open-multi-agent-overview.md](open-multi-agent-overview.md)（纵向 DAG 编排框架，对照样本）
- desktop `docs/subagent-live-status-handoff.md`（纵向状态通道 handoff）
- desktop `.local/docs/design/spec/channel-automation.md` / `channel-post.md`（channel-watch 设计 spec，本地不入库）