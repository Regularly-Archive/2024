# Percho Fork 设计：Insighta 桌面工作台

> 状态：设计定稿待评审
> 日期：2026-10-04
> 分支：research/deepseek-harness-ui
> 上游：[Jaxton07/percho](https://github.com/Jaxton07/percho)（385★，MIT，Electron + React 19 + Tailwind 4 + Zustand）

## 1. 背景与决策链

为 Insighta（.NET 通用 Agent 框架）寻找图形 UI 的调研结论：

| 路线 | 结论 |
|---|---|
| dsh Web UI 冒充 | ❌ 私有协议、成本极高 |
| MyAgents adapter | ❌ AGPL 传染、bus factor = 1 |
| ACP 适配层 | ⏸ 降级为未来补充（生态杠杆大但偏 coding 场景） |
| Claude Code GUI wrapper（Nimbalyst 等） | ❌ UI 概念模型绑定 coding（diff/worktree），与通用 agent 定位冲突 |
| **fork Percho + run 模式 + IPC 权限往返** | ✅ **选定**：通用 Agent 工作台形态、MIT、66% 代码与内核解耦 |

关键事实：Percho 嵌入的是 Pi SDK 的**进程内对象接口**（非协议），Insighta（.NET）无法冒充；
正解是 fork 后替换 backend 的内核对接层，`insighta run` 子进程（每 turn 一进程 + session resume）
作为内核接入形态——与 MyAgents 驱动 Claude Code CLI 的已验证模式同构。

## 2. Percho 架构概况

```
packages/shared    3.2K 行   IPC 契约（类型化通道表 ch("domain:action")<Args,Ret>，单一事实源）
packages/backend   19.4K 行  Electron 主进程；27/70 文件引用 Pi SDK（唯一内核接触面）
packages/desktop   31.6K 行  renderer 211 文件（components 133 / stores 30 / plugins 9 / lib 22）
```

核心机制（Insighta 版全部保留）：
- `wireSession()`（pi-backend.ts:500）：PermissionGate 创建 → 事件订阅 → Registry 登记（幂等 + 防泄漏兜底）
- `PermissionGate`（permissions/gate.ts）：pending Map + alwaysAllowed Set + confirm() 返回 Promise + respond() 完成——**与 Insighta 侧 IpcPermissionHook 镜像同构**
- `transcript/reducer.ts`（22.3K）：事件流 → UI 行归约，含错误卡折叠、压缩分割线时序、回放映射
- LAN companion（lan/server.ts，28.3K）：QR 码多端接入（浏览/发消息/远程审批）

## 3. 复用清单

| 层 | 模块 | 判定 |
|---|---|---|
| shared | ipc-channels 通道表、SessionMeta/UiState/Permission/SubagentRunData/TodoItem 契约 | ✅ ~95% 原样保留 |
| shared | transcript reducer + mapping（事件归约/回放） | ✅ 保留，只换事件词汇表（§6） |
| backend | PermissionGate、SessionRegistry、session/（hydration-gate/stream-guard/single-flight）、project/trust、slash-commands、lan/ | ✅ 内核无关，保留 |
| desktop | renderer 全套 UI | ✅ 基本全保，砍 Pi 特性入口（§4） |

## 4. 舍弃清单（已拍板）

| 项 | 决策 | 说明 |
|---|---|---|
| tools/context-evaporation（45K） | 舍弃 | 与 Insighta MicroCompact 三级降级功能重复。**方法论借鉴**：决策单调持久化（full→snip→stub 只升不降）+ replay 离线调参逐字节同构——引入我们的 Memory/压缩校准 |
| tools/subagent | 替换 | 用 Insighta `DelegateTool`；**run card 只读检视 UX 保留**（数据源换子会话 artifact） |
| tools/channel-watch（55K） | 舍弃 | Pi 专属 IM 渠道域 |
| tools/webfetch / show-image / todo | 替换 | Insighta 内置工具已有对应物 |
| packages/ catalog + 扩展生态 UI | 舍弃 | Pi 扩展生态专属 |
| branching / fork / recall | 舍弃 | Pi 消息树概念，Insighta 会话为线性 JSONL；Rewind 列为 v2 候选（dsh/MyAgents spec 有现成设计可参考） |
| thinking-level | **映射保留** | Percho UI 档位开关 → `ReasoningConfig`（default/fast/off/balance/deep），Insighta 现成设计 |
| LAN companion | 保留 | 即 `insighta web` 想做的事，白得 |

## 5. 契约层中立化

契约层渗透点仅 2 处，均在 `shared/src/session.ts`：

1. `import type { AgentSessionEvent as PiAgentSessionEvent }`（纯类型，编译期擦除）
2. `type SessionEvent = PiAgentSessionEvent | SubagentMutexEvent | StreamGuardTrippedEvent`（L448）

改造：定义 `InsightaEvent` 联合（§6 映射后的形状）替换 `PiAgentSessionEvent`，
`SessionEvent = InsightaEvent | SubagentMutexEvent | StreamGuardTrippedEvent`。
其余契约（SessionMeta/UiState 等）注释明确"独立于 pi 内部类型"，实测零 Pi 依赖。

## 6. 事件词汇表映射（fork 的主要智力工作）

> **2026-10-08 更新**：通读 Percho 源码后，本节初版映射假设已由 `percho-kernel-swap-design.md` 替代并细化。关键修正：Pi `turn_start/turn_end` ≈ Insighta `RoundStart/RoundEnd`（每轮 LLM 调用），而非 Turn（下表该行有误）；`AgentTurnStartEvent` 已拍板增加 `Input` 字段。

Pi 侧词汇表提取自 transcript reducer/mapping 实际处理的变体：

| Pi 事件 | Insighta 对应 | 映射 |
|---|---|---|
| agent_start / agent_end / agent_settled | AgentTurnStartEvent / AgentTurnEndEvent | ✅（settled ≈ TurnEnd 后的静默确认，可合成） |
| message_start / message_update / text_delta | AgentLlmStreamEvent | ✅（message_update 增量合并到文本行状态） |
| thinking_delta | AgentLlmStreamEvent → ThinkingDeltaEvent | ✅ 直通（StreamEvents.cs:12-14） |
| toolcall_start / toolcall_delta / toolcall_end（LLM 层调用流） | AgentLlmStreamEvent → ToolCallStart/Delta/EndEvent（含 ArgumentsDelta + Partial 快照） | ✅ **直通**——两侧命名同源（StreamEvents.cs:15-17、95-119），映射成本≈0 |
| tool_execution_start / end | AgentToolStartEvent / AgentToolEndEvent（含 ResultPreview + Artifact） | ✅ |
| tool_execution_update | AgentToolProgressEvent（Status/Output/Heartbeat） | ✅ |
| turn_start / turn_end | ❌ 初版有误：Pi turn = 一轮 LLM 调用+工具执行 ≈ AgentRoundStart/RoundEnd；agent_start/agent_end 才是 Turn | 见 percho-kernel-swap-design.md §1.1 |
| compaction_start / compaction_end | AgentContextCompactedEvent（含 strategy / pre-post tokens / messages 指标） | ✅ **直通**——事件已存在，run 协议经 agent.event 原样透出（`$type=agentContextCompacted`，序列化测试锁定）；Pi 侧 start/end 可由单事件合成 |
| auto_retry_start / auto_retry_end | LLM Resilience OnRetry（现仅 Warning 日志） | ❌ v1 丢弃（2026-10-04 元培确认） |
| queue_update | Percho 自有排队（backend 实现，与内核无关） | ✅ 不经内核 |
| session_info_changed（🆕 2026-10-13 补，初版漏提取：处理在 use-session-event-bridge 而非 transcript reducer） | Insighta `run.started.title` 字段合成（标题主回合前同步生成，帧必带；bridge.wireRun 翻译，desktop 会话命名修复） | ✅ 事件合成（同 compaction 的合成模式）；renderer 零改动 |
| bash / edit / read / write / grep / glob / ls / image（工具特化卡片） | 按工具名特化渲染 → 改挂 Insighta 工具名（read_file/edit_file/bash/web_fetch...） | 🔄 改映射表 |
| stream_guard_tripped / subagent_mutex | Percho 自有合成事件 | ✅ 保留机制 |

## 7. IPC 权限往返协议（找回逐次审批）

依据：`IToolHook.OnBeforeExecutionAsync` 返回 `Task<ToolHookResult>`（含 AllowAlways），
天然支持挂起等待；CLI 版 ToolPermissionHook（SelectionPrompt）已验证该模式。

```
insighta run 子进程（--permission-mode ipc）         Percho backend（宿主）
─────────────────────────────                        ──────────────────
IpcPermissionHook.OnBeforeExecutionAsync
  1. stdout 写 {type:"permission_request",  ────────→  JSONL 按 type 分派
     id, tool, args 摘要}                              → 规则引擎查 allowAlways 规则
  2. 注册 TCS 挂起                                     → 未命中弹 approval dock
  3. 等 response 或超时（默认 Deny）                   用户决策 once/always/deny
  4. stdin 收到 {id, decision}            ←────────   stdin 写回
  5. 完成 TCS → AgentLoop 继续
```

要点：
- stdout 复用 RunJsonlWriter（permission_request 与 AgentEvent 同流混排，type 区分）；
  stdin 读完 RunRequest 后闲置，作反向通道
- 超时默认 Deny 防挂死；abort 时 pending TCS 全部置 Deny（联动 CancellationToken）
- AllowAlways 两层：Agent 会话内缓存（ToolHookResult.AllowAlways）+ 宿主侧跨 turn 持久规则
  （PermissionGate.alwaysAllowed + workspaces.json 落盘，现有逻辑）
- **SecurityPolicyHook 不受影响**：`EvaluateWhenToolAlwaysAllowed` 保证 deny_list 不可被宿主 allow 绕过
- ask_user 同通道变体（request/response 往返）
- 协议形状与 Claude Code `-p` control_request 同构，未来其它"spawn 外部 CLI"宿主可复用

## 8. Insighta 侧改动清单

| 项 | 估算 | 说明 |
|---|---|---|
| run `--permission-mode ipc` + IpcPermissionHook + stdin reader | 1.5-2 人日 | 硬拒绝清单仅在 mode=none 时生效 |
| ask_user IPC 变体 | 0.5 人日 | 同通道往返 |
| 中断恢复一致性验证 | 1-2 人日 | kill 后悬空 tool_call 的 resume 投影（最需实测的风险点） |
| RunStarted 元数据补全（标题/时间） | 0.5 人日 | UI 会话卡片 |
| thinking 档位 → ReasoningConfig 透传 | 0.5 人日 | run 参数 |
| ~~compaction/retry 独立事件~~ | 0 | compaction 事件已存在且 run 协议直通（映射表 ✅，无需开发）；retry v1 丢弃（元培确认） |
| **合计** | **~4-6 人日** | 全部为增量，不动现有 CLI 路径 |

## 9. 分期施工计划（清理后置，2026-10-04 元培确认）

| 阶段 | 内容 | 估算 | 验收标准 |
|---|---|---|---|
| 0 | **Insighta 侧 run 协议增强**（§8 全部，主仓库内，不碰 fork） | 4-6 人日 | `insighta run --permission-mode ipc` 经 wscat 式脚本实测：request 往返 / 超时 Deny / kill 后 resume 一致 |
| 1 | **Fork 基线**：`InsightaAI.Agent.Desktop/`（已就位，upstream remote 已挂）→ npm install → 原版跑通 | 1-2 人日 | 上游原版在本机完整可用（会话/审批/LAN），作为改造对照基线 |
| 2 | **对接 spike**：shared 渗透点替换（InsightaEvent）→ backend 新 InsightaSession（spawn run）→ wireSession 接线 → 最小链路：createSession → 发消息 → 流式文本渲染 | 3-4 人日 | 一条会话在 GUI 里流式出字，事件映射表骨架建立 |
| 3 | **全面对接**：事件映射全量落地（transcript/mapping）、权限往返接 PermissionGate、abort/多会话/resume、thinking-level → ReasoningConfig、工具特化卡片改名 | 5-7 人日 | 日常使用无阻塞性缺口；审批 dock 全流程可用 |
| 4 | **Insighta 面板 + LAN**：记忆/Skills/delegate run card；LAN companion 对接 run 模式 | 3-5 人日 | 差异化面板可见；手机扫码可浏览+审批 |
| 5 | **清理（最后）**：删 Pi 特性 UI（branching/recall/extension/packages）、tools/context-evaporation、channel-watch、subagent 内嵌实现；patches/ 目录审计；卸载 Pi SDK 依赖；patches 与 scripts 清点 | 2-3 人日 | `grep earendil` 零残留（除 upstream remote） |
| 合计 | | **18-27 人日** | |

原 v1 估的 15-22 人日未含独立基线阶段与清理段，本表修正。

## 10. 风险与 v2 路径

- **事件语义差异**：Pi message_update（全量快照流）vs Insighta LlmStream（增量）——spike 阶段优先验证
- **冷启动延迟**：每 turn 一进程 1-3s（MCP + SQLite + LLM 客户端初始化）——可感知；缓解：进程预热池（v1.5）
- **上游漂移**：Percho 迭代快（2 个月 385★），fork 后自行扛 merge；shared/desktop 与内核解耦良好，冲突面可控
- **v2 升级路径**：backend 的"内核客户端"抽象成接口，run 子进程实现 → SignalR/WS 常驻服务实现（消除冷启动、细粒度 abort、fork/recall 有条件回归）。服务化契约 = run JSONL 事件契约，不另起炉灶
