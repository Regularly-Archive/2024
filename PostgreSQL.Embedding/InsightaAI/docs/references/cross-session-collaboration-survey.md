# 跨会话协同与会话唤醒机制调研

> 状态：调研方向文档（2026-11-16，元培与 Insighta 桌面侧会话讨论定稿）。供后期立项参考，**不是施工 handoff**。2026-11-26 补录 §4.8（纵向 delegate 后台化与完成通知，元培与 Insighta CLI 侧会话讨论）。2026-12-10 补录 §4.9（收件箱信封协议：全局根定稿 + 六家消息格式深挖对照）、§4.10（inbox 收敛为内核底座消息总线：Endpoint 抽象定稿 + 分期路线，综合 ChatGPT/Gemini 外部意见甄别采纳）与 §4.11（session endpoint 具体设计：三态门 + 双消费者排空 + 投递流水线，正式设计文档前置稿）。**下一步：据此起草正式设计文档。**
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

- 信箱：`sessions/{父sessionId}/inbox/{invocationId}.json`，后台 runner 完成时落一条（status / result 预览 / artifact 引用 / childSessionId）。符合 Insighta storage-first 基因（todos.json 直读、LAN observer 同族）：持久、离线不丢、desktop 可直读展示。**〔2026-12-10 注记〕**该路径形态已被 §4.10 底座化收敛取代：信箱统一为 `~/.insighta/inbox/` 全局根（endpoint 目录含 `{role}` 段，见 §4.10.1），纵向完成通知改走同一总线、type=subagent。本条保留作决策脉络存档。
- 排空时机：AgentLoop 的 turn 边界（不中断在途工具调用——七条不变量第 2 条）。busy 时排队，resume 时提示未读报告；父进程死了信箱留着，resume 补读，无需 liveness 管理。
- 形态：新增事件类而非伪装用户消息（来源是系统不是人），注入走完整管线（脱敏、持久化、correlation 回链）。
- 引擎无关：Insighta 子代理与 pi 派发（pi 侧本就缺 followUp，后台化顺带补齐 fire-and-forget）都可后台化。

**哲学门（与 §5 决策 #2 同族）**：idle 状态下完成通知能否**主动触发新 turn**——允许则 agent 有了自主行动链（用户离场后自主接力），这是 Phase 2"自我监控"与 Phase 3 的边界；v1 建议先做被动可见 + turn 边界排队，idle 自动唤醒做成独立开关单独拍板。

**体量估计**：比横向 MVP（§6）小一档——寻址（agent_id）、payload（SubagentInvocationResult）、静态预授权（profile）全部现成，增量只有信箱协议 + delegate background 变体 + turn 边界排空。2026-11-09 子代理路线定稿时把 background 委派变体放进不做清单（"`run --profile` 协议在，按需启用"），本次讨论即"需求已到"。

### 4.9 收件箱信封协议（2026-12-10 补录）

§4.1 传话员 + §4.8 信箱的协议具体化。触发目录定稿为 `.insighta/inbox/{sessionId}/{type}/{id}.json`，type 首发为 handoff，未来扩展 im、定时任务等 trigger。

**已定决策**（元培拍板）：

- **全局根** `~/.insighta/inbox/`：不挂项目，适用于整个 insighta 内核——CLI 内核与 desktop 是同一协议的两个消费者，协议必须两边中立（CLI 无 desktop 在场时自己排空；desktop 无 CLI 唤醒语义时文件是唯一事实源，不变量 7）。
- **{sessionId} = kernelId**：发送方（会话 agent / im 网关 / scheduler）只知道内核 ID；desktop 句柄是进程内存态不可作地址。desktop 侧配套缺口：kernelId→handle 反查 + 从未打开过的会话按 kernelId 直接 resume 的 bridge 入口。
- **信封/载荷分离**：调度器只解析信封、路由与防环；`payload` 对 desktop 不透明透传——新增 type 或 payload 字段不需 desktop 发版（契约面最小化，反「四处同步」）。
- **消费 = rename `{id}.json.done`**：目录活跃文件即待投队列（重启扫描即离线对账，对应 §1.3 session_start 对账）；rename 原子性给出独占消费权（未来 desktop + daemon 双消费者不双投）；审计保留（不变量 6）。对比 Claude 的单文件数组 + flock + 整体重写方案：一文件一消息天然无锁，文件名唯一即互斥。

#### 4.9.1 六家消息格式对照（2026-12-10 深挖）

- **A2A**（最标准化）：[官方 spec](https://a2a-protocol.org/latest/specification) 定义 Task（`id/contextId/status/artifacts/history/metadata`）/ Message（`messageId/role/parts/taskId?/contextId?`）/ Part（恰好一个 `text|raw|url|data` + `mediaType`）/ Artifact（`artifactId/name/description/parts`）。两个可移植思想：**contextId 把相关 tasks 与 messages 分组成协作链**（我们防环按链计数的协议基础）；**执行不透明**——agent 只交换声明的能力与内容，不共享内部计划/prompt/工具（不变量 1 的协议级表述）。「结果 SHOULD 作为 Artifact 回」而非消息。
- **Claude Code**（最贴近文件总线）：信箱 = JSON **数组**文件（非 JSONL），字段 `from/text/summary/timestamp/color/read` + 服务端写入时追加 `msg_id/msg_v/type`；结构化系统事件是 text 字段里塞 stringified JSON——**双层编码反面教材**（事件伪装文本再套信封，解析两层；我们的 type 放信封层）。写协议：校验 → 建 `[]` → flock `.json.lock` → 重读校验 → 追加 → 原子重写。两条纪律值得吸收：**读时校验每一条，非法条目报错移除但不阻断合法投递**；**写成功才算发送**（磁盘满 → 发送端收到错误，什么都没发）。跨会话入口准入三态 `crossSessionInbound: allow/ask/refuse`（[文档](https://code.claude.com/docs/en/cross-session-messaging)）；信箱协议细节来自社区逆向（[claudecodecamp](https://www.claudecodecamp.com/p/claude-code-agent-teams-how-they-work-under-the-hood)、[官方 agent-teams](https://code.claude.com/docs/en/agent-teams)）。
- **OpenClaw**：`sessions_send` 出入参 schema 严谨（[源码](https://github.com/openclaw/openclaw/blob/main/src/agents/tools/sessions-send-tool.ts)、[session-tool](https://docs.openclaw.ai/concepts/session-tool)）。两条语义：**送达 ≠ 完成**——`targetDisposition`（queued/steered）与 `delivery.status`（pending/skipped）「均非目标完成回执」，完成确认走 reply；**幂等重试**——重试发现原 admission 仍 pending 时返回 `sentBeforeError: true` + 原 runId，让发送方先检查再重试。
- **dsh-superagent**：工作单元叫 **Ticket**（Trigger/Thread 经 Eval 授权后创建），Router/Worker 分层；engine 带 **Outbox** 出站队列 + **Effects** 副作用队列统一落 store；源状态持久化游标（`github-cursor:` 等）；records 带显式 schema version（[007-architecture](https://github.com/deepseek-ai/dsh-superagent-prototype/blob/main/docs/007-architecture.md)）。
- **Codex planner JSONL**（[discussion #3898](https://github.com/openai/codex/discussions/3898)）：任务字段 `id/role/cwd/message/context_files/rules.write_root/allow_write_globs/forbid_write_globs/shell_allowed/deps`——**权限边界随任务走**（任务粒度的防权限洗白，不变量 3 的 payload 化）。社区稳健模式：planner 产出 validated tasks → **external scheduler 认领/租约** → 隔离 worker → 写 artifact → supervisor 验证合并；「Codex 不做队列管理者，队列在系统外」——与我们「文件做事实源，常驻层做投递」同构。
- **Hermes**：无文件信箱（stdout 注入），其 payload 对应物是主库 `SubagentInvocationResult`（§4.8），见 4.9.2 第 7 条。

#### 4.9.2 修订吸收（九条）

1. **correlationId → contextId**：A2A 的 contextId 证明「协作链」抽象在跨组织协议里成立；回信沿用发送方 contextId，防环按链计乒乓（同链往返计一次，减少误杀）。
2. **送达/完成两层分离**（OpenClaw）：rename done = 送达消费；replyTo 回信 = 完成。信封不设「completed」类字段混淆两层。
3. **id 即幂等键**（OpenClaw sentBeforeError 的文件总线等价）：发送 = 写文件，同 id 已存在 → 视为已发送，跳过或比对，不产生第二条。
4. **准入三态接入投递矩阵**（Claude crossSessionInbound）：接收方会话级 `allow/ask/refuse`——ask 即 Held 语义（§3 第 3 条），通知人批准后才唤醒。
5. **信封引入 body + refs**（A2A Part/Artifact 轻量化）：`body` 内联短文本（im 类正文，≤8KB 超限发送端即拒，§2.1 同款）；`refs` 指针数组承载唤醒文案要拼的文档路径——模型醒后第一轮不必浪费一次工具调用读信封（channel-watch 固定一行唤醒文案的改良：带 summary + 指针，仍不搬正文）。
6. **权限边界建议进 handoff payload**（Codex rules）：`allowWriteGlobs/forbidWriteGlobs/shellAllowed` 作为 type 自治字段，调度器不解释，由唤醒 run 的 --permission-policy 与 CLI 侧策略消费。
7. **引用两态对齐主库资产**：`SubagentInvocationResult` 的 `SessionId`（可回放）vs `SessionReference`（仅可打开，agent-invocation-design.md:103-108）——信封 refs 里引用会话/工件时保留同样区分，不得把「仅可打开」送进结构化回放管道。
8. **双层编码禁令**（Claude 反面教材）：事件类 trigger（如空闲通知、定时任务到期）走信封 type 字段，绝不把结构化 JSON 塞进 body 再套一层。
9. **schema version 显式化**（dsh）：信封 `version` 从 1 起；未知高版本 → 毒丸处理（记日志 + passive 点亮，不 crash 不重试）。

#### 4.9.3 信封最终草案

```jsonc
// ~/.insighta/inbox/{sessionId}/{type}/{id}.json；写方纪律：临时文件+同目录 rename，防半截 json
{
  "version": 1,
  "id": "01JD7Z...",                    // ULID/UUIDv7：时间有序，目录序即时间序；幂等键
  "type": "handoff",                    // handoff | im | scheduler | ...；UI 分类标签，语义分发在 payload 自治
  "from": { "kind": "session", "id": "<kernelId>" },   // kind: session | pi | external
  "createdAt": "2026-12-10T16:44:51+08:00",
  "summary": "一行摘要（通知条 + 唤醒文案）",
  "body": null,                         // 可选内联短文本 ≤8KB；handoff 类省略
  "refs": [                             // 可选指针数组（≤16 条），唤醒文案拼装用
    { "name": "handoff-doc", "path": "D:/proj/docs/handoff.md", "description": "契约变更清单" }
  ],
  "contextId": "01JC...",               // 协作链 ID：回信沿用；防环按链计数
  "replyTo": null,                      // 本消息若为回信，指向原消息 id
  "delivery": "wake",                   // 发送方意图 wake | passive（哲学门 §5-7 的消息侧门）
  "payload": { /* type 自治，desktop 不透明透传 */ }
}
```

投递语义矩阵（发送方 delivery × 接收方 inbound 三态，fail-safe 落交集）：

| 发送方 \ 接收方 | allow | ask（Held） | refuse |
|---|---|---|---|
| wake | 空闲自动开新轮 | 通知人批准后唤醒 | 不投递 |
| passive | 只点亮未读 | 只点亮未读 | 不投递 |

**仍待拍板**：delivery 默认值（handoff 默认 wake 还是 passive，关联 §5-7 哲学门）；ask 准入的 UI 形态；接收方 inbound 开关放 ui-prefs 还是会话记录（牵涉 §5-4 记录扩展契约）。

### 4.10 inbox 收敛为内核底座消息总线（2026-12-10 补录）

元培定位：**长期把 inbox 下沉为整个内核底座的统一消息总线**——handoff、subagent、im、定时任务、未来的 agent teams 都长在上面；但落地从 session 场景起步。§4.9 是 session 视角的信封协议，本节把抽象层级抬到底座视角，并综合外部意见（ChatGPT / Gemini）甄别采纳。

#### 4.10.1 Endpoint 抽象：Session 只是第一种接收者

- **Endpoint** = 可收消息的实体。v1 只有 session endpoint（id = kernelId）；P1 前后按需增加 role endpoint（agent teams 的角色/标签路由）、binding endpoint（im 渠道）。**寻址逻辑层与物理层分离**：endpoint 目录允许带语义段（`{role}` 等），解析钩子把逻辑地址折算成目录段——目录结构不因新 endpoint 类型而改。
- **落地路径收敛**（修正 §4.8 与 §4.9 的双轨）：统一 `~/.insighta/inbox/{endpoint}/{role?}/{type}/{id}.json`。纵向完成通知（§4.8）改走同一总线（type=subagent，payload=SubagentInvocationResult 瘦身引用），`sessions/{父}/inbox/` 形态废弃（§4.8 已加注记）——避免两套扫描/清理/消费逻辑。
- **Message / WorkItem / Execution 三分**（概念分层，采纳自外部意见但收窄）：信封（Message）与工作项（WorkItem，如 handoff 文档）落盘；**Execution 绝不落盘成实体**——running/idle 等运行态是观测不是记录（§4.2「运行态不落盘」纪律不变，常驻层的 runs map 是唯一判据）。消息里至多带 `dispatch` 提示字段，执行状态不进总线。
- **信封补显式 `to` 字段**：`to: { endpoint, role? }`。职责边界写死：**信封 to 只服务校验与审计自包含**（文件挪位/隔离后仍可追溯），**路由事实永远在目录结构**——不因信封可寻址就支持「按信封投递」。
- **type 三件套拆分**：`type`（大类，UI 分类与准入默认值）、`payloadType`（schema 标识，如 `handoff.v1`）、`payloadVersion`（整数，随 payloadType）。调度器只认信封字段的原则不变（§4.9 payload 不透明）。

#### 4.10.2 可靠性：消费状态机与认领协议

rename 消费只覆盖 happy path；多消费者（CLI 排空 / desktop bridge / im 网关 / 未来多 worker）下补全状态机：

```
{ id }.json          → pending（唯一入队形态，写方 tmp+rename 原子落位）
{ id }.json.claim    → claimed（消费者先 rename 到自己队列：{queue}.claim-{consumer}-{ts}，崩溃自动过期回 pending）
{ id }.json.done     → consumed（终态：已投递）
{ id }.json.failed   → failed（终态：投递失败——目标不存在/准入拒绝/超限/毒丸）
{ id }.json.dead     → dead（终态：死信，人工/半自动处置，绝不自动重放——双执行风险大于重投收益）
```

- **认领即独占**：claim rename 成功者获得唯一处置权（Windows 同目录 rename 原子）。
- **崩溃恢复**：claimed 超过租期（如 10 分钟）→ 任一消费者可收回归 pending；幂等键仍是 id（§4.9 第 3 条）。
- **送达 ≠ 完成**两层保持（§4.9 第 2 条）：done/failed 是投递态；完成回执只走 replyTo 回信。
- **审计保留**：failed/dead 不删除，GC 只清 done（§4.10.5）。

#### 4.10.3 权限收敛：交集原则与 payload 只收紧

- **信任等级按 type 差异化**：session 发起（对等，可信度中）< scheduler（用户预授权）≈ subagent（父授权传递）< im（外部输入，最低）。准入裁决 = **发送方/触发源权限 × 目标会话策略取交集**，任何一侧收紧即生效。
- **payload 权限字段精确语义**（修正 §4.9 第 6 条）：`allowWriteGlobs / forbidWriteGlobs / shellAllowed` 仅作**收紧声明**——只能缩小目标会话既有策略的边界，绝不允许扩大；下游（CLI 唤醒 run 的 --permission-policy）不得借 payload 提权。防洗白表述升级为不变量 3 的总线版。
- **im 类特殊纪律**：外部内容永不可携带 `delivery: wake`（外部输入不准直接开新轮），且唤醒文案必须标注来源不可信。

#### 4.10.4 按 type 的默认值矩阵（替代单一默认值争论）

| type | delivery 默认 | inbound 默认 | 理由 |
|---|---|---|---|
| handoff | passive（哲学门保守侧） | allow | 会话间移交，人可见即可 |
| subagent | wake | allow | 父授权传递，回父会话闭环 |
| scheduler | wake | allow | 用户预授权的定时触发 |
| im | passive | ask | 外部输入必须人过目（Held） |

同 contextId 续聊（对端已确认过的协作链）可放宽一档：passive→wake 升级仍记录审计。默认值只影响未显式声明的信封；用户级总开关（同 channelWatchEnabled 形态）可整体关闭任一 type。

#### 4.10.5 GC 与生命周期

- `.done` 保留 N 天后清理（默认建议 7 天）；`.failed/.dead` 保留至人工处置，超期归档不删除。
- 会话删除/归档 → 孤儿信封转 `.failed`（终态可审计），不静默消失。
- GC 与订阅豁免同族（§1.3 session-gc 先例）：有活跃订阅/未消费消息的 endpoint 不清理。

#### 4.10.6 分期路线（底座视角重排 §6）

- **P0 底座契约（立项前定死）**：Endpoint 抽象与身份生命周期（kernelId 之外 role/binding 的出生与死亡）、路径收敛（§4.8 废弃落地）、消费状态机（4.10.2）、权限交集原则（4.10.3）、Message/WorkItem/Execution 边界。
- **P1 通用协议**：信封 v1 终稿（含 to / payloadType / payloadVersion）、按 type 默认矩阵、ack/reply/complete **语义**定义（文件总线阶段动词 = 文件操作，API 签名是 CLI 内核契约的事，不在本文展开）、重试/死信/清理/审计策略。
- **P2 场景接入（从 session 起步）**：① session-to-session handoff（§4.1 传话员 + §4.9 信封首发）；② subagent 后台化完成通知（§4.8 改走总线）；③ im gateway（Held 门 + 来源不可信标注）；④ scheduler；⑤ agent teams 通信（role endpoint + 逻辑寻址钩子）。
- **P3 基础设施演进**：多 Store 实现（文件 → SQLite/远端）、多 Delivery Runtime、endpoint 动态发现、跨机器（§7 Hermes #132061 线索）、订阅/路由/过滤完善。
- **明确不做**：Execution 落盘（运行态是观测）、按信封路由（目录是唯一事实源）、死信自动重放、agent 间加密（§2.2 反面教材）。

### 4.11 Session endpoint 具体设计（2026-12-10 补录，正式设计文档前置稿）

§4.10 抽象的第一个实例化：session endpoint = kernelId 身份 + 三态门 + claim 竞态裁决 + 「见过的会话才自动接力」。

#### 4.11.1 身份与三态生命周期

| 状态 | 定义 | 投递语义 |
|---|---|---|
| **cold** | kernelId 存在（sessions.jsonl 有记录），本 desktop 进程从未打开 | 只被动可见（列表未读标记），**不自动唤醒** |
| **mounted** | bridge runs map 有映射（本进程打开过/跑过），当前无 run | 可自动唤醒（delivery×inbound 门控） |
| **running** | 有活 run 进程 | 排队，文件留 pending |

- **cold→mounted 之间必须设门（本节最重要安全阀）**：desktop 重启后 runs map 清空 = 全部 cold；若「idle 即唤醒」，启动扫描会把所有带 pending 的会话挨个 spawn——「重启 = 全库自动接力」，哲学门（§5-7）失守。mounted 资格只由「人在本进程打开过该会话」授予，可做 per-session 开关（默认关，已挂 §5-8）。
- **出生**：首轮 run 的 run.started 观测到 kernelId 时 lazy 建目录。目标不在场就投不进 → failed（`target_absent`）。
- **死亡**：会话删除（desktop session-ops deleteInsightaSession）→ 孤儿信封转 failed（`target_deleted`），不静默消失（§4.10.5）。
- **failed 落盘形态**：终态文件 = 原信封 + `_failure: { code, detail, at }`（claim 独占后改写，不与 pending 竞争）。

#### 4.11.2 双消费者排空（协议中立）

- **desktop 传话员**：watcher 常驻 + 空闲时 spawn resume run（本节主体）。
- **CLI 内核**（desktop 不在场）：resume 会话时 AgentLoop 首轮前扫信箱，未读消息作为事件注入上下文（§4.8 resume 补读的通用化）。
- 竞态（desktop 将 spawn 时人恰好发消息触发 CLI 排空）由 §4.10.2 claim rename 裁决。回滚规则补充：**消费者明确失败（spawn 失败/权限拒绝）→ 立即回滚 pending**，不等租期；仅消费者崩溃（无人回滚）靠租期回收。

#### 4.11.3 desktop 投递流水线

```
fs.watch（3s 防抖）→ 扫描 {kernelId}/ 全目录（watch 事件会丢，扫描才是事实核对）
  → 逐条 pending：
      目标 cold？                                  → 亮未读，跳过
      running / pendingPermissions / pendingAsks？ → 跳过（等空闲钩子）
      delivery×inbound 不过？                      → ask 亮待批准；refuse 转 failed
      claim → 组装 task → spawn resume
        成功 → done（改写）
        失败 → 回滚 pending
空闲钩子（run 退出 then，desktop bridge.ts:510）→ 只扫该会话 pending（批量排空：一次 run 携带 n 条摘要）
desktop 启动 → 全量扫描 → 只做未读点亮，不 spawn
```

#### 4.11.4 唤醒 run 组装

- `insighta run --session <kernelId> --task-file` 直接 resume——绕过 handle；**bridge 缺口**：需加 `promptKernel(kernelId, task)` 入口 + kernelId→handle 反查（bridge 现只有正向映射，`isKernelSessionActive` 靠遍历）。
- `--permission-policy` 沿用会话存档档位（bridge permissionModes）；**im 类强制 default**——外部输入不允许 full-access 无人值守（§5-1 的具体化建议）。
- model/thinking 不带，走 CLI 解析链回落会话 override（与 registerHandle 既有语义一致）。
- 无人值守 run 的 ask_user/权限请求照常浮 UI，不静默批准（§4.5）。
- task 文案 = 固定模板 + summary + refs 路径（§4.9 第 5 条），多条堆积合并投递、逐条 claim。

#### 4.11.5 UI 事件面（走现有 bridge eventEmitter 管道）

- `inbox_received`：未读点亮（会话列表徽标）
- `inbox_wake`：自动接力发生（附消息摘要，审计可见）
- `inbox_held`：ask 准入待批（批准条）

**desktop 侧实现缺口清单**：promptKernel 入口、kernelId→handle 反查、inbox watcher 挂载（ChannelWatcher 复用，root=`~/.insighta/inbox`）、消费状态机落盘、三个 UI 事件。watcher / LoopGuard 防环资产内核无关可直用（§1.3）。

## 5. 决策清单（待元培拍板）

1. **唤醒 run 权限档位**：沿用会话存档档位 / 强制保守档 / 按消息声明？
2. **发前确认（Held 模式）是否默认开**；何时放开自主发送？
3. **完成通知去向**：发送会话 / 仅人 / 两者？
4. **记录扩展契约**：lifecycle / label / doing 字段形状，CLI 投影变更与桌面映射的时机。
5. **MVP 范围确认**：零记录改动起步（title + 预览 + updatedAt + bridge liveness + 人确认）。
6. **纵向后台化快车道**（§4.8）：delegate background 变体是否先于横向 MVP 落地，作为纵向完成通知的独立切片？
7. **idle 自动唤醒**（§4.8 哲学门）：完成通知触发新 turn 的开关语义与默认值（v1 建议默认关，被动可见起步）。
8. **mounted 门默认语义**（§4.11.1）：cold 会话只被动可见、mounted 才可自动接力——per-session 开关是否提供？默认关？

## 6. 分期建议

- **纵向后台化切片（候选先行，§4.8）**：delegate background 变体 + sessions/{id}/inbox 信箱 + turn 边界排空 + resume 未读提示。零桌面依赖，纯 CLI 内核 + 现有 invocation 资产。
- **MVP（单向 handoff 唤醒）**：session_list / session_send + bridge 调度 + 文件收件箱 + LoopGuard + 发前确认 + 完成通知给人。
- **P2**：label/doing 记录扩展、自报状态、steer（stdin 契约扩展）、主题频道、双向自主消息（Held 跑顺后放开）。
- **明确不做**：共享任务列表 / teams 编排、嵌套 spawn、agent 间通信加密、跨机器（暂）。

## 7. 扩展线索（后续调研方向）

- **A2A（Agent2Agent）协议**：Google 发起、Linux Foundation 治理、150+ 组织参与；与 MCP 互补（A2A = agent 间通信，MCP = agent 连工具）。~~后续调研~~ **已于 2026-12-10 深挖其消息模型（Task/Message/Part/Artifact/contextId），直接吸收进信封协议 §4.9**；跨机器/跨进程场景再评估 Agent Card / 发现层对齐。[Linux Foundation 公告](https://www.linuxfoundation.org/press/a2a-protocol-surpasses-150-organizations-lands-in-major-cloud-platforms-and-sees-enterprise-production-use-in-first-year)、[官方 spec](https://a2a-protocol.org/latest/specification)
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