# Percho 内核替换设计：事件映射与集成（阶段 2）

> 状态：设计定稿，实施未开始。
> 前置阅读：`docs/architecture/percho-fork-design.md`（fork 总体设计、§3 复用清单、§6 初版映射表）。
> 本文是通读 Percho 源码（shared 3.2K / backend 19.4K / desktop 31.6K 行）+ Insighta 事件体系后的**逐条映射与缺口处置方案**，替代 §6 的初版假设。

## 0. 结论摘要

1. **流式词汇同源**：Insighta `StreamEvent`（text_delta / thinking_delta / toolcall_start|delta|end）与 Pi `assistantMessageEvent` 判别符一致，映射≈直通。
2. **结构性错位**：Pi `turn_start/turn_end` ≈ Insighta **`RoundStart/RoundEnd`**（每轮 LLM 调用+工具执行一次）；Pi `agent_start/agent_end` 才对应 Insighta `TurnStart/TurnEnd`。
3. **四个缺口**（user 行固化 / toolResult.details / auto_retry / compaction_start）均有低成本处置（§4）。
4. **权限桥**：`PermissionGate` 语义（pending Map + alwaysAllowed + resolve）原样保留，实现为 Insighta `IToolHook`。
5. **降压红线**：Percho 两起生产事故的教训（§6）作为映射层设计规则——**禁止往事件里塞累积快照**。

## 1. 事件词汇对照总表

Percho 的 SessionEvent = `Exclude<AgentEvent, "agent_end">` + 扩展（`pi-coding-agent/dist/core/agent-session.d.ts`）。渲染消费面以 `shared/src/transcript/reducer.ts` switch 为准。

### 1.1 生命周期

| Pi SessionEvent | 携带 | Insighta 对应 | 处置 |
|---|---|---|---|
| `agent_start` | — | `AgentTurnStartEvent` | 直映。✅ 已定：`AgentTurnStartEvent` 增加 `Input` 字段（用户输入原文），reducer 的 user 行固化改由此驱动 |
| `agent_end(willRetry)` | messages | `AgentTurnEndEvent` | 直映。`Result.Status` → runEnded；重试态见 §4-C |
| `agent_settled` | — | TurnEnd 后置 | reducer 用作兜底固化 + pending LLM error 落卡；映射层在 TurnEnd 后合成 |
| `turn_start(turnIndex)` | turnIndex | `AgentRoundStartEvent.Round` | **错位映射**：turnIndex ← Round 号 |
| `turn_end(message, toolResults)` | assistant 终态 + 工具结果数组 | `AgentRoundEndEvent` | **错位映射**：RoundEnd 只有 Round+HasToolCalls。assistant 终态取本轮流式 `DoneEvent.Message`（`StreamEvent done` 携带完整 Message），合成 turn_end 帧喂 reducer |

### 1.2 消息流（reducer 二级分派 `assistantMessageEvent`）

| Pi assistantMessageEvent | Insighta StreamEvent | 处置 |
|---|---|---|
| `text_delta {contentIndex, delta}` | `TextDeltaEvent {ContentIndex, Delta}` | 直通 |
| `thinking_delta {contentIndex, delta}` | `ThinkingDeltaEvent {ContentIndex, Delta}` | 直通 |
| `toolcall_start {contentIndex, partial}` | `ToolCallStartEvent {ContentIndex, ToolName, ToolCallId}` | 直通（Insighta 侧字段更干净，工具名无需从 partial 里挖） |
| `toolcall_delta {contentIndex, delta, partial}` | `ToolCallDeltaEvent {ContentIndex, ArgumentsDelta, Partial}` | 直通 |
| `toolcall_end {contentIndex, partial}` | `ToolCallEndEvent {ContentIndex, ToolCall}` | 直通（Insighta 带规范 ToolCallBlock，等价 Pi 的最终 partial） |
| `text_start/text_end/thinking_start/thinking_end` | `TextStart/TextEnd/ThinkingStart/ThinkingEndEvent` | reducer 只看 type；透传即可 |
| — | `StreamStartEvent` / `DoneEvent{Reason,Usage,Message}` / `ErrorEvent` | Pi 无对位。Done 映射层内部消费（合成 turn_end 终态）；Error → LLM error 卡（§4-D） |

宿主侧映射：`AgentLlmStreamEvent{StreamEvent}` → 合成 Pi `message_update{assistantMessageEvent}` 帧。

### 1.3 工具执行

| Pi SessionEvent | Insighta 对应 | 处置 |
|---|---|---|
| `tool_execution_start {toolCallId, toolName, args}` | `AgentToolStartEvent {ToolCallId, ToolName, Arguments}` | 直通 |
| `tool_execution_update {toolCallId, partialResult}` | `AgentToolProgressEvent {ToolCallId, ToolName, Progress(Status/Output/Heartbeat)}` | Progress.Output → partialResult.output delta；Status → details.progress（subagent 卡用，§5） |
| `tool_execution_end {toolCallId, result{content,details}, isError}` | `AgentToolEndEvent {ToolCallId, ToolName, IsError, ResultPreview, Artifact}` | **缺口 B**（§4-B）：details 结构化载荷缺失 |

### 1.4 会话级扩展事件

| Pi SessionEvent | Insighta 对应 | 处置 |
|---|---|---|
| `compaction_start / compaction_end(status)` | `AgentContextCompactedEvent {Strategy, Pre/PostCompactTokens}` | **缺口 C**：只映射 end（status=done + tokens 指标）；"压缩中"态 v1 放弃 |
| `auto_retry_start/end {attempt, delayMs, error}` | 无（v1 决定：LLM Resilience OnRetry 保持日志） | **缺口 D**：不映射，"重试中"提示缺失，接受 |
| `session_info_changed` | 会话标题后台生成 | 映射层消费标题结果后合成（title 字段） |
| `queue_update` | 无对应（follow-up 队列是宿主功能） | 阶段 2 由 Electron 宿主自持队列，不经内核 |
| `entry_appended` / `summarization_retry_*` / `bash_execution_update` | 无 | reducer 不消费，丢弃 |
| `stream_guard_tripped` | 无对应 | Percho 特有熔断（§6 事故防御），Insighta 事件轻量不需要 |
| `subagent_mutex` | 无 | Percho 第三方 subagent 工具遮蔽的合成事件，Insighta delegate 原生支持，丢弃 |
| `thinking_level_changed` / `model_select` | `ReasoningPreference` 会话创建时固定 | v1 静态，丢弃 |
| `input {text, images, source}` | （宿主 invoke） | reducer 用它做 user 行回显/打断标记；✅ 改由 TurnStart.Input 驱动后丢弃 |
| `user_bash` | 无 | 丢弃 |

### 1.5 Insighta 独有、Pi 无对位

| Insighta 事件 | 去向 |
|---|---|
| `AgentUserPromptEvent {Input, MessageId?}` | **进公开事件流**（2026-11-06 正名，CLI `4665c7a`）：映射为 `message_start(user)` 且携带 `messageId`，是用户消息权威事件；旧版（Hook 专用不进流）的会话由 `AgentTurnStartEvent.Input` 兜底合成 |
| `AgentErrorEvent {ErrorMessage, Recoverable}` | Percho LLM error 卡机制（§4-D）的补充信号源 |
| `AgentToolProgressEvent.Heartbeat` | 终端心跳，桌面端可降级为"仍在执行"状态文本 |

## 2. 关键不变量（映射层必须维持）

1. **双数据源等价**：实时流 reducer 终态 ≡ 历史回放投影终态。Percho 靠 Pi 消息终态权威；Insighta 侧对应 `messages.jsonl` → `ChatMessage` 投影（`toBranchSessionMessages` 的对位物，branching 已舍弃故更简单）。
2. **toolResult 正文不进事件**：Percho `event-slim` 剥除 content 正文、renderer 只读 details/增量 output；Insighta ToolEnd 只带 100 字符 Preview + Artifact 引用——架构一致，映射层不得引入大载荷。
3. **权限 fail-safe**：Percho gate `dispose()` 全部 resolve(false)；Insighta IpcPermissionHook 超时/EOF fail closed 到 Deny——桥接实现沿用 Deny 兜底。

## 3. 权限桥设计

Percho：`PermissionGate.confirm(title, message, meta) → permission_request 事件帧 → renderer respond(id, answer) → resolve(bool)`；`allowAlways` 进会话级 `alwaysAllowed` Set，`allowDir` 由 PiBackend 落 `workspaces.json` 项目记忆。

Insighta 侧落地：**`IToolHook` 实现**（Electron 宿主进程内），不复用 stdin/stdout 的 `IpcPermissionHook`（那是 run 子进程协议）：

```
InsightaAgentHost（进程内嵌 Agent）
  └── DesktopPermissionHook : IToolHook
        ├─ pending Map<requestId, TaskCompletionSource<bool>>   ← PermissionGate 同构
        ├─ alwaysAllowed Set<string>（会话级）+ 项目记忆（沿用 workspaces.json 格式，保持数据兼容）
        ├─ emit → IpcChannels.PermissionRequest（renderer / LAN 双消费者）
        └─ respond(requestId, allow|allowAlways|allowDir|deny) → TCS.SetResult
```

- `kind`（bash/path.write/path.read/other）与 `suggestDir` 元数据：Percho 由内置权限扩展产生；Insighta 侧 Hook 自行按 ToolName/Arguments 推导（read_file/grep/glob → path.read；write_file/edit_file → path.write；bash → bash），规则评估链（permissions.json deny → 边界 → 记忆 → ask）v1 先做 deny + ask 两档，边界/临时区逻辑后补。
- LAN 双消费者天然成立：`PermissionGate.listPending()` 快照语义对应 LAN `/api/snapshot.pendingPermissions`。

## 4. 缺口处置

**A. user 行固化** ✅ 已拍板：`AgentTurnStartEvent` 增加 `required string Input`。Agent.cs 触发点填充（Turn 开始处输入已知）。映射层合成 Pi `message_start(role=user)` 帧或直接改造 reducer 的 user 行入口（阶段 2.1 定）。

**B. toolResult.details 结构化载荷**：`AgentToolEndEvent` 不加字段（避免核心事件膨胀）。映射层合成：
- subagent 卡：订阅 `delegate` 工具的 Progress 转发（`CliInsightaSubagentAdapter` 的子 Agent 文本/round/子工具状态已在 Progress 管道）→ `details.progress`
- edit 卡：v1 只显示"已修改 {path}"（ToolStart.Arguments 有 path），diff 预览留在权限确认阶段（ToolPermissionHook 已有 ShowDiffPreview）
- todo 看板 / show_image 卡：Insighta 无对应工具，卡片逻辑闲置，不阻塞
- 后续如需结构化扩展：优先复用 `ToolResult.Metadata` 事件化，不改 ToolEnd 事件形状

**C. compaction"压缩中"态**：v1 放弃。`AgentContextCompactedEvent` → 单条 compaction 分割线（done）。如需"压缩中"提示，未来在 `SessionMemoryCompactStrategy` 执行前后补成对事件（记入 Insighta TODO，非本阶段）。

**D. LLM error 卡**：Percho 从 `turn_end.stopReason==="error"` 生成 pending 卡、`agent_end` 落卡。Insighta 对应：`StreamEvent.ErrorEvent` / `AgentErrorEvent` 实时落"本轮失败"卡；`AgentTurnEndEvent.Result.Status=Failed` 时盖终态。reducer 的 `buildRoundErrorCard` 复用，数据源改由 ErrorEvent 供。

## 5. 特殊工具卡清单（renderer 依赖 → Insighta 现状）

| renderer 卡 | 数据源 | 阶段 2 处置 |
|---|---|---|
| bash 输出卡 | tool_execution_update 增量 | ✅ ToolProgress.Output 直映 |
| todo 看板 | tool_execution_end.details.todos | 闲置（无 todo 工具） |
| subagent 进度树 | details.progress（subagent 工具） | ✅ delegate Progress 直映 |
| edit diff 卡 | details.patch | 降级为"已修改路径"（diff 留在权限确认） |
| show_image | details.images | 闲置（视觉走 read_image → 预览文本） |
| 图片附件（user 行） | message_start user content images | TurnStart.Input v1 只带文本；多模态输入阶段 2.x 补（Input 改为结构化或加 Images 字段） |

## 6. 降压红线（来自 Percho 事故复盘，`session/event-slim.ts`）

- **0.4.6 冻结**：Pi 每条 delta 携带 `partial` + 顶层 `message` 两份全量快照 → O(n²) 放大，3 分钟 12.7GB trace。→ 映射层任何事件不得携带累积快照；Insighta delta 只有增量串，**保持住**。
- **0.5.2 白屏**：toolResult 终态在 4 个事件重复携带（image base64 ×4 ≈ 2MB/次）压垮 renderer。→ Insighta 的 Preview 上限 + Artifact 外置已规避；映射层合成 turn_end 时 toolResults 只带 Preview/Artifact 引用，不带全文。

## 7. 实施顺序

| 阶段 | 内容 | 验收 |
|---|---|---|
| **P2.1 会话流跑通** | `AgentTurnStartEvent.Input`；`InsightaAgentHost`（进程内嵌 Agent，单一会话）；事件映射层 Pi 帧 + reducer 复用（nuget/project ref 引 shared）；renderer 沿用现有 transcript 视图 | 发消息 → 流式渲染 → 工具卡 → turn 固化；与原版并排目检 |
| **P2.2 权限** | `DesktopPermissionHook`（IToolHook）+ renderer ApprovalDock 对接 + allowAlways/项目记忆 | bash/write 触发确认卡；allowAlways 会话内免再确认；LAN 端 pending 可见 |
| **P2.3 历史回放与多会话** | `messages.jsonl` → ChatMessage 投影；SessionRegistry 对接；compaction 分割线 | 重启后历史完整；压缩线正确渲染 |
| **P2.4 LAN** | projector 接 Insighta 事件；M1 只读先通，M2 remoteControl 走 P2.2 的 Hook | 手机观察实时流 + 远程审批 |

P2.1 完成前不动 renderer；映射层以**合成 Pi SessionEvent 帧**为产物（不是新契约），renderer/reducer/LAN projector 零改动——这是"逐步替换"的关键：先把内核换掉，契约层原样，再谈契约中立化（fork 设计 §5）。

## 7.1 实施进度（2026-10-09）

**已落地（InsightaAI.Agent.Desktop 仓库 master）：**

| 阶段 | 状态 | 交付物 |
|---|---|---|
| 阶段 0 IPC 协议 | ✅ `7c33e97` | `insighta run --permission-mode ipc --task-file` 宿主可控子进程；权限 stdin 应答；超时/EOF fail-closed |
| P2.1 事件映射 | ✅ | `event-mapper.ts`（宽容解析 + Pi 帧合成）、`agent-host.ts`（spawn/resume/abort），10 单测 |
| P2.2 会话桥 + 权限 | ✅ `19b688a` / `44f2cf2` | `bridge.ts`（run 生命周期 + 权限路由）、`aware-backend.ts`（withInsighta 垫片）、main 接线，16 单测 |
| bash 假死修复 | ✅ `5700a68` | `LocalShellExecutor` 子进程 stdin 隔离：宿主 IPC 控制管道被 shell 子进程继承，读 stdin 的命令（如 weibo-cli 的 python 包装器）永久挂死；修后 `Start()` 即 Close 使子进程拿到 EOF。实机验证 bash 结果正常返回 |

**实施偏差（相对本文件原设计）：**

- P2.1 原设计"进程内嵌 Agent"改为 **`insighta run` 子进程 + stdout JSONL**：复用阶段 0 IPC 协议，崩溃隔离好、无需 NuGet 嵌入；代价是每条消息一次进程启动（实测可接受，resume 靠 `--session`）。
- P2.2 原设计 `DesktopPermissionHook`（进程内 IToolHook）随子进程方案自然消失：审批走 IPC `permission.request/response` 帧，allowAlways 由 Insighta 侧 `permissions.json` 会话级持久化（跨 run 生效）。
- main 接入方式为 **`withInsighta` Proxy 垫片**（`insighta-` 前缀分流 + onEvent/onPermissionRequest/onPermissionResolved 三订阅合并），`registerIpc` 与 renderer 零改动；`INSIGHTA_BACKEND=1` 环境变量控制新建会话走向。
- `initLanObserver` / watchdog 暂用真 PiBackend：Insighta 会话不进 LAN（P2.4 处理）。

**实机验证（2026-10-09，Percho 桌面）：**纯文本流式 + thinking 折叠 + 工具卡（whereami 真实执行）+ 权限卡审批 → allowAlways 落盘 → 同会话 3 轮 resume（单 `messages.jsonl` 多轮、无新目录）+ 会话记忆 hook 正常；与 Pi 历史会话并存无冲突。

**进展（2026-10-12，Percho 桌面侧栏）：**

- ✅ 左侧边栏**会话列表与项目列表已可加载**（`sessions list --json` / `project list --json` 投影接入，projects-workdir 链路桌面侧打通）。
- ✅ **删除项目 bug 已修复**（`project remove` 相关，2026-10-12 修复落地）。
- ❌ **历史会话读取/加载未支持**：列表可见，但打开历史会话（`getSessionMessages`，`messages.jsonl` → SessionMessage[]）尚未接入——P2.3 未完成。

## 7.2 下一步目标（2026-10-09 与元培对齐后更新）

1. **P2.3 历史回放**（下一站；2026-10-12 状态：会话/项目列表加载已通，删除项目 bug 已修复，`getSessionMessages` 未实现，打开历史会话仍不可用）：`getSessionMessages` 实现（`messages.jsonl` → SessionMessage[]）；Insighta 会话可恢复（listSessions 集成或固定入口）；标题生成（当前固定 "Insighta"）。验收：重启桌面后 Insighta 会话可打开、历史完整、继续对话不丢上下文。
   - **同期做 TODO #25 中断恢复一致性**：桌面关窗口 = 强杀 run 子进程，悬空 tool_call 概率远高于 CLI；P2.3 验收恰恰依赖 resume 成功，不先修必踩坑。方案已有定论：`GetLlmHistoryAsync()` 投影层注入合成 tool 结果。
   - **同期做 bash 超时兜底**（2026-10-13 完成）：`LocalShellExecutor` 默认 120s（构造可覆盖），超时 `Kill(true)` 进程树后排空管道、保留已收输出，`ShellResult.TimedOut` 标记 + BashTool 渲染 `[timeout]` 行指引模型拆步或后台运行；外部取消语义不变（OCE 传播）。
2. **P2.4 LAN**：observer 接 bridge 事件流（垫片上提为公共包装或单独接线）；手机端观察 Insighta 实时流 + 远程审批（M2）。**远程设置页红线**：P2.5 起 settings IPC 承载明文敏感配置，LAN 会话不得直读——LAN 投影层禁止 settings 通道或对 apiKey / MCP env / headers 做字段过滤；CLI 输出层不承担此职责（本机信任域原样输出）。
3. **P2.5 设置域切换**（2026-10-09 新增，元培确认）：桌面设置页从 Pi 域配置切到 Insighta 配置，**CLI 命令面作为契约**，桌面不直读 `~/.insighta/` 配置文件——配置分层合并（默认值 < 配置文件 < 环境变量 < 部署覆盖）后的有效视图只在 C# 侧，桌面复刻合并语义必然漂移。
   - **现状缝隙**：`agent-host.ts` spawn 不传 model/provider，桌面设置页写的是 Pi 域配置，对 Insighta 会话完全不生效（用户选了模型、会话仍用 CLI 默认模型）。
   - **四域分工（零新配置文件、零目录结构变更）**：
     - `config` → 模型/供应商/Auth 持久配置。补 `config get --json`、`config set`、`models list --json`（模型选择器清单：已配置模型 key + 默认标记 + 思考能力摘要）。敏感值（apiKey、MCP env/headers）**原样输出**：配置文件本身明文落盘，CLI 掩码不构成真实保密边界，反而破坏 UI 编辑回显；本机同一信任域，可见性由桌面 UI（眼睛输入框）控制，敏感性标注是桌面的字段元数据。
     - `mcp` / `skills` → 各自独立命令域，不与 config 混合。项目级 + 全局两级已有语义，补 `--json` 输出（按 scope 分组：各组带 `path` 与条目数组，UI 分区直接映射）与作用域参数。仅 `list` 加 `--json`；变更类子命令（add/install/remove/uninstall）以 exit code + stderr 作为结果信号，无需 JSON。
     - `run` → `--model <key>`（新增，值为 config 已配置的模型 key，桌面选择器闭环最短）+ `--thinking`（已有）。会话中切换模型/推理强度走请求通道；会话级模型偏好是桌面 UI state，Insighta 不为它发明持久化。
   - 纯宿主设置（channelWatch、UI 插件、LAN、主题）留桌面侧，不入 Insighta 配置。
   - 子进程红利：每条消息一次 spawn = 配置改动下条消息即生效，无需热重载/通知机制。
4. **阶段 3：移除 Pi 依赖（终局，2026-10-09 元培确认）**：Insighta 直接实现 IPC 契约面 → 收缩契约（Insighta 不支持的能力从 UI 隐藏/降级：fork/recall、slash commands、todos、extensions）→ 删 `pi-backend.ts` 与 `withInsighta` 垫片 → 清包依赖。纪律：PiBackend 自 `44f2cf2` 起冻结，禁止新增代码；所有新代码进 `insighta/` 命名空间。

## 8. 遗留决策（实施中定）

- reducer 的 user 行入口改造成走 TurnStart.Input 还是合成 message_start 帧（倾向后者，renderer 零改动）
- `AgentTurnStartEvent.Input` 的多模态演进（结构化输入块 vs 并列 Images 字段）
- extensions/插件生态（Percho ui-plugins）阶段 2 不做，留待阶段 3
- **阶段 3 前置：删 Pi 后存量 Pi 会话处置**——只读兼容（保留会话列表可回看、不可续聊）还是彻底不管？决定 `withInsighta` 垫片是直接删除还是保留一个只读遗留层。
