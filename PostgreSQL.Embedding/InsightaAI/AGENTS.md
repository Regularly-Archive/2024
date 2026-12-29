# InsightaAI — Agent 上下文

> 本文件供 Insighta 在新会话中快速恢复项目上下文。由 Insighta 与元培共同维护。

## 项目定位

InsightaAI 是一个 AI Agent 框架，支持 LLM 推理、工具调用、上下文管理、多模型适配、记忆系统和多 Agent 编排。

**项目根目录**：`D:\Projects\2024\PostgreSQL.Embedding\InsightaAI`
**项目生日**：2026-05-30（commit `464fac1e`）
**运行时**：.NET 9.0，全局工具 `insighta chat`

## 架构概览

### 源代码结构

```
src/
  InsightaAI.Agent/          核心 Agent 引擎
  InsightaAI.Agent.Cli/      CLI 入口（Commands / Apps{Chat,Run,Config} / Hooks / Services{AgentHost,Inbox,Sessions,Subagents} / UI / Models，见「CLI 项目目录与命名空间重构」）
  InsightaAI.LLM/            LLM 抽象层（IChatClient 包装）
  InsightaAI.LLM.OpenAI/     OpenAI 适配器（含 Responses API）
  InsightaAI.LLM.Anthropic/  Anthropic 适配器
  InsightaAI.LLM.Gemini/     Gemini 适配器
  InsightaAI.Agent.Diagnostics/  OpenTelemetry 诊断
  InsightaAI.Agents.Orchestrator/  L3 多 Agent 编排（进行中）
```

### Agent 核心三层

```
Agent.cs                → 初始化、依赖管理、系统提示词、事件消费、Hook 触发、事件日志
AgentLoop.cs (318行)    → 核心循环（LLM 调用 → 工具执行 → 消息累积）
ILoopContext.cs (40行)  → 消息管理、上下文压缩
```

### LLM 三层抽象

```
Adapter (IAdapter)       → OpenAI / Anthropic / Gemini / StepFun / DeepSeek
  └── Provider           → 具体供应商
      └── Model          → 具体模型
```

### 上下文压缩三级

| Level | 策略 | 触发阈值 | 效果 |
|-------|------|---------|------|
| 1 | MicroCompact | 45% | Full → Preview → Placeholder → Removed 渐进降级 |
| 2 | SessionMemoryCompact | 65% | Anchored Summary + 生成会话记忆 |
| 3 | TraditionalCompact | 80% | 全文摘要替代历史消息 |

### 上下文配置

压缩阈值和 CLI 上下文占用率统一基于可用输入预算：`MaxContextTokens - ReservedForOutput`。

```yaml
MaxContextTokens: 64,000
ReservedForOutput: 16,384
MicroCompactThreshold: 45%
SessionCompactThreshold: 65%
TraditionalCompactThreshold: 80%
```

### Hook 体系

- `IToolHook` — 工具执行前后拦截（权限控制、日志）
- `IAgentEventHook` — Agent 生命周期观察（Turn/Round Start/End，记忆抽取、Telemetry）
- `IUserPromptEventHook` — 用户消息已接收后的异步观察（审计、标题、指标）；不可修改、拒绝或阻塞输入
- LLM `ErrorEvent` 只映射为 `AgentErrorEvent`，不再作为 `AgentLlmStreamEvent` 透传；CLI、Hook 与日志统一消费该 Agent 级事件，随后以无助手消息的 `Failed` `AgentTurnEndEvent` 收束本轮
- 四个 Trigger 方法统一为 fire-and-forget 并行调度，通过 `SafeInvokeHookAsync` 处理异常（仅日志，不上报前台）
- Hook 触发在 `yield return` 之前执行，确保消费者提前退出时不丢失关键工作
- `AgentEventHookContext` 仅能由 `Create()` 创建，持有不可变事件快照；Round Hook 的轮次统一从 `context.GetEvent<TEvent>()` 读取
- RoundStart 在上下文压缩和动态 System Prompt 重建后触发，接收实际 LLM 输入的消息快照

### 日志系统（2026-07-23）

- Agent 依赖 `ILogger<Agent>`（`Microsoft.Extensions.Logging.Abstractions`），不直接引用日志实现
- CLI 层通过 Serilog + `Serilog.Sinks.File` 提供文件日志
- 日志路径：`~/.insighta/logs/{date}.log`（按天滚动，保留 14 天）
- `Agent.LogEvent()` 记录 TurnStart/End、RoundStart/End、ToolStart/End、Error、ContextCompacted
- 跳过 `AgentLlmStreamEvent`（避免日志爆炸）
- LLM HTTP 常规请求噪音静默（0aca788）：`System.Net.Http.HttpClient.LlmClient` 与 `Polly` 两个 source 提到 Warning，正常请求零日志；重试可见性由 `InsightaAI.LLM.Resilience`（OnRetry → Warning）与 Polly v8 重试事件（Warning）承担


## 最新架构变更

### 跨会话协同 Inbox 线（2026-12-10 → 12-29）

- 需求起点：2026-12-10 元培"人工转达"痛点 → 三态门调研（docs/references/cross-session-collaboration-survey.md §4.9-4.11）→ Phase 2 落地（a3d3859）→ 五轮演进至 refactor/inbox-protocol-cleanup（3fc1c41）。**术语**：delivery = active/passive，`DeliveryActiveAlias="wake"` 为历史名/读侧别名（旧文档与对话中的 wake 一律读作 active）。
- **机制**：session_send 工具（active 唤醒 spawn 子进程 resume / passive 躺队列）→ desktop inbox-watcher.ts 消费（active/wake 双认）→ 接收方 resume 时 ReceiveAsync 注入（system_injection）。审批走权限门（TerminalPermissionHook / IpcPermissionHook + allowAlways 会话持久化），工具内 ask 已移除。GC：.done 墓碑收缩 + .receipt 历史确认后删除 + failed/dead 保留；`_locks/` 用 LockFileEx 字节范围锁，crash-safe。
- **协议集中化（3fc1c41）**：InboxFileName 为磁盘队列协议名的单一事实源（pending/claim/terminal/tombstone/tmp/lock 的全部构造与判定，HandoffInbox 16 调用点收敛）；UlidGenerator 独立提取（Crockford Base32 固定 26 字符，首字符 [0-7]）；delivery 词表常量化（DeliveryPassive/Active/ActiveAlias）。pi 二轮 review Approve（0 Major；2 Minor 修复：死常量删除、LocksDirectory 收拢）。**实弹回归闭环**：3 会话 passive 投递 + active 唤醒闭环（spawn resume 约 1 分钟内开工）+ 完整往返（send→queue→resume 注入→回复→tombstone GC），全量 1499/1499。
- 遗留：CLI `inbox send --active` 命令面参数；team 多播设想已存档等编排层落地（fan-out-at-send 模式下传输层零改动）。设计：docs/architecture/inbox-cross-session-wake-design.md。

### 系统提示词四层架构（5bb3c69）

```
Layer 1: core-instructions.txt   框架内置规则（工具协议、安全、格式）
Layer 2: AGENTS.md（本文件）      项目级上下文
Layer 3: AgentConfig.CustomInstructions 用户自定义指令（默认留空）
Layer 4: Dynamic Context          Skills / MCP / Memory（每轮重建）
```

**关键文件**：
- `Prompts/core-instructions.txt` — Layer 1 静态规则
- `Context/SystemPrompt/SystemPromptBuilder.cs` — 纯函数组装器
- `Context/SystemPrompt/SystemPromptParams.cs` — 输入参数
- `Agent.cs:BuildSystemPromptAsync()` — 每轮调用 Builder

### Skills & MCP 动态管理

- Layer 4A 始终展示全部 Skill 的名称和描述；已激活 Skill 另外在 Layer 4D 注入完整 Instructions
- `list_skills` 工具供 Agent 运行时查询所有可用技能及激活状态
- `activate_skill` 工具激活技能后将 Instructions 注入系统提示词
- `_activatedSkills` List<ISkill> 替代 `_skillInstructions` 字符串累加
- `LoadAgentsMd()` 懒加载，仅读一次

### Memory 索引与活跃快照（2026-08-04）

- `SqliteMemoryProvider` 是运行时主存储，使用 SQLite FTS5 `trigram` 召回候选；`FileMemoryProvider` 保留作迁移和兼容实现。
- `RunStreamAsync()` 在用户 Turn 开始时创建一次 `ActiveMemorySnapshot`，其中 `CoreEntries` 每轮常驻、`ActiveEntries` 按当前输入召回；同一 Turn 的所有 LLM Round 复用该不可变快照。
- 访问统计是粗粒度信号：进入 `ActiveEntries` 和 `search_memory` 返回结果各记一次；Core 常驻注入不计数。排序以 FTS 词法相关性为主，并最多施加 10% 的访问频率和 5% 的近期访问修正。
- 快照通过 `ActiveMemorySnapshot.FormatAsString()` 生成 Prompt 文本，避免 Agent 承担记忆展示逻辑；当名称只是描述的截断前缀时，仅保留完整描述以消除重复。
- 自动注入的初始门槛已启用：输入至少 3 个 trigram，候选至少命中 2 个且覆盖 50% 查询片段；短而宽泛的输入只带 Core。`MemoryManager` 会将候选筛选原因（不含输入和正文）写入本地 Debug 日志，后续据此校准初始值。

### 记忆存储路径变更（2026-08-06）

→ 库在 `~/.insighta/memories/memories.db`，会话记忆在 `~/.insighta/sessions/{id}/memories/`（2026-08-06 迁移，运行时自动建空库，旧库手动迁）。原文见 docs/agents-archive.md。

### WebFetch 内容提取（2026-08-05）

→ AngleSharp 提取 article/main + ReverseMarkdown 转 Markdown，format=html/text/markdown 宽容回退。原文见 docs/agents-archive.md。

### 消息持久化顺序（2026-08-05）

→ 消息追加与持久化回调均异步等待完成，杜绝 fire-and-forget 写入丢历史。原文见 docs/agents-archive.md。

### CLI 用量展示：上下文占用图标调整（2026-08-06）

→ 上下文占用显示 🪟（window emoji，非记忆含义）；≥90 红 / ≥70 黄 / 其余绿。原文见 docs/agents-archive.md。

### 工具权限预览：write_file 加入 diff 预览（2026-08-06）

→ write_file 与 edit_file 共用 ShowDiffPreview（write 以空串为旧内容，全绿 +）。原文见 docs/agents-archive.md。

### 工具权限确认国际化（2026-08-06）

→ SelectionPrompt 走 CliStrings + 枚举 ToolPermissionChoice 匹配（MenuChoice<T> 模式）；**严禁本地化文本做 switch**。原文见 docs/agents-archive.md。

### CLI 协议感知的多行输入（2026-08-11）

→ 协议感知粘贴折叠（bracketed paste / VT 边界才折叠，不猜字符数），Shift+Enter 换行 Enter 发送；设计见 docs/tools/multiline-paste-input-design.md。原文见 docs/agents-archive.md。

### CLI 对话事件时间线（2026-08-12）

→ ● 助手文本 / ○ 工具调用 / ⎿ 结果 / ◆ 权限与 ask；HangingIndentWriter 不注入硬换行；标题后台 best-effort；`/` 命令候选。原文见 docs/agents-archive.md。

### 工具进度与串行消费边界（2026-08-21）

- `IToolProgressReporter` 让工具以 `Status` / `Output` / `Heartbeat` 报告旁路进度；Runtime 先脱敏，再以 `AgentToolProgressEvent` 从 `RunStreamAsync()` 有界分发。过程文本不进入 LLM 上下文或会话历史；bash 逐行转发 stdout/stderr，`delegate` 转发子 Agent 的文本、round 与子工具状态。
- CLI 的 `ToolProgressWindow` 是纯呈现状态：按 `ToolCallId` 保留最近 6 行 / 2 KB，交互式终端通过 Spectre `Live` 临时显示，工具完成后仍由普通 `ToolEnd` 块输出权威结果。窗口的增删改和渲染使用同一把锁，防止 Live 刷新与 progress 写入并发修改集合。
- 串行 `ToolCallExecutor` 不再只等待前一个工具任务结束：每个 Tool Call 有独立 event channel；只有消费端处理完前一个 `ToolEnd` 并继续枚举，才启动下一个工具。CLI 因而能先收束前一最终结果，再显示下一工具的权限确认，避免 ToolEnd 结果混入确认块。并行分支保持原有并发语义。
- Spectre `Live` 不能与 `SelectionPrompt` / `ask_user` 并行拥有终端。CLI 的交互权限场景应使用串行工具执行；仍需在真实交互终端完成这一组合的回归验证。设计见 `docs/tools/tool-progress-reporting-design.md`。

### web_search 进度接入与短工具渲染边界（2026-09-22）

→ 短工具进度价值集中在 Status，结果清单归 Tool End 预览；**工具不得为渲染引入 sleep**。原文见 docs/agents-archive.md。

### MCP 工具调用元数据管道（2026-07-21）

→ ToolResult.Metadata 两层填充（server 身份 + 本地配置），TelemetryWrapper 统一入 trace；遗留见 TODO #12。原文见 docs/agents-archive.md。

### CLI 配置启动时序（已完成）

→ Bootstrap（Program.cs）与 Runtime 分离；环境变量优先级：进程 > CliConfig.Envs > 默认值。原文见 docs/agents-archive.md。

### Telemetry 会话级懒加载（2026-08-06）

→ 仅真正进入 chat 会话才初始化 OTel；管理命令零开销；OTLP timeout 1s 快速失败。原文见 docs/agents-archive.md。

### MCP Telemetry 与本地可观测性栈（2026-08-13）

- MCP 工具结果元数据由 `ToolCallHandlerTelemetryWrapper` 统一写入 trace：远端握手身份使用 `mcp.server.*`，本地配置使用 `mcp.config.*`；不把工具参数、endpoint、description、sessionId 或 userId 写入 Prometheus label。
- Telemetry endpoint 统一使用 `INSIGHTA_OTLP_ENDPOINT`；`INSIGHTA_OTEL_ENDPOINT` 已废弃。CLI 仅在真正进入 chat 会话后初始化 Telemetry。
- 本地栈位于 `tools/observability/`：OTel Collector 接收 OTLP（4317/4318）、转发 trace 到 Jaeger（16686），并以 9464 暴露 Prometheus scrape endpoint；Prometheus（9090）供 Grafana（3000）查询。启动：`docker compose up -d`。
- Grafana 由 provisioning 加载四个 Dashboard（`tools/observability/grafana/dashboards/`）：`InsightaAI Overview`（健康摘要）、`InsightaAI Tools`（工具延迟/成功率/Skill Top 5）、`InsightaAI Agent`（Round 延迟、平均每 Turn Round 数）、`InsightaAI LLM`（按模型的请求量/延迟/Token/Cache）。修改 JSON 后需 `docker compose restart grafana` 才会重新加载。
- Overview 第一行是 Agent turns 与 LLM requests；第二行是 token 概览（总量、cache hit ratio、uncached input、input:output）；其余为按模型的 LLM/Agent 延迟与速率。仅 cache hit ratio 低于 90% 标红，token 总量不是错误信号。
- Tools 只统计 `gen_ai_tool_is_allowed=true` 的实际执行：延迟为 p50/p95；成功率、失败率分别显示 Top 5 工具，权限拒绝不算执行失败。Skill 激活在通用 `ToolCallHandlerTelemetryWrapper` 中从 `activate_skill` 参数读取名称，成功且允许时写 `insighta.skill.activation`；不改动 Skill 实现。Skill 面板显示 Top 5 名称及 Activations。
- Skill Counter 首次增量可能发生在 Prometheus 首次 scrape 之前，故面板用 `max_over_time(counter[$__range])` 展示可见进程累计量，而不是 `increase()`；它不是跨已结束 CLI 进程的全局用量。

### Dashboard 复核与 Anthropic 归一化（2026-08-14）

→ Anthropic InputTokens 归一化含 cache（口径统一）；**短生命周期 counter 用 max_over_time 而非 increase**（跨进程归零教训）。原文见 docs/agents-archive.md。

### AgentBuilder 与 AgentFactory

`AgentBuilder` 是 Agent 级服务组合入口。它注册默认 `ToolRegistry` 和显式依赖，支持 `ConfigureServices()` 扩展当前 Agent 的服务集合，并在 `Build()` 时创建 Agent 专属 ServiceProvider。`AgentFactory` 只负责准备 CLI 业务依赖，再交给 Builder 组装；`Agent` 释放时负责释放该 Provider。旧的显式构造函数暂时保留，用于兼容现有调用方。

### Agent 安全策略与工具结果脱敏（2026-08-17）

- `Agent/Security/` 集中 `DenyRule`、不可被 AllowAlways 绕过的 `SecurityPolicyHook`、`ISecretRedactor` 及默认 pipeline；CLI 将 `security.deny_list` 映射到 `AgentConfig.DenyRules`，当前只对 `bash` 生效。
- `ToolResultProcessor` 在 artifact、上下文投影、`AgentToolEndEvent` 预览之前统一脱敏；覆盖 JSON / XML 片段、`.env` / INI / YAML 风格键值、连接字符串、PEM 私钥与 URI 密码，敏感键包含 `API_KEY`、`SECRET_KEY`、`password`、`token`、`secret`、`key` 等。
- `read_file` 输出含文件元数据、行号和 Tab，不能只按原始文件正文解析。键值脱敏遵循 `FileEditTool` 的换行策略：先将 CRLF/CR 规范为 LF 匹配，再恢复原换行风格，避免 Windows `\r\n` 与多行 `$` 锚点导致漏脱敏。真实样例已验证 JSON、XML、连接串、YAML、`.env` 与纯文本均不泄露机密。带引号 JSON 键的字符串 value 保留为 `"key": "[REDACTED]"`，并保留尾部逗号。
- 为防止脱敏展示文本污染文件，`write_file.content`、`edit_file.old_string` 与 `edit_file.new_string` 一旦包含 `[REDACTED]` 即拒绝；`edit_file` 的精确替换继续使用 `read_file` 缓存的原始全文。

### Agent Invocation 与受限 Subagent（2026-08-21）

- `InsightaAI.Agents.Subagents` 提供不依赖 CLI、Agent 或 Orchestrator 的公共契约：`SubagentDefinition`、Catalog、Adapter、Dispatcher 以及 invocation context / request / result；命名 Definition 可来自本地文件、数据库或服务端，临时 Definition 可由编排直接构造。
- CLI 的 `LocalSubagentDefinitionStore` 从全局 `~/.insighta/subagents/{id}/subagent.json` 读取和管理定义；它实现宿主无关的 `ISubagentDefinitionStore` CRUD 契约，未来可由数据库或远程实现替换。`insighta subagents init` 非覆盖式安装 reviewer、explorer、planner 模板；Subagent 是可独立完成工作、跨项目复用的流程，不绑定工作区。`CliInsightaSubagentAdapter` 复用 `AgentFactory` 创建独立子会话，并将 user、父 session 和父 tool call 写入存储关联。
- 核心只有一个 `DelegateTool`（参数为 `agent_id`、`task`）；宿主以 `IAgentDelegationHandler` 实现 Definition 查找、Dispatcher 调用和输出边界。它声明 `PreferPersistence`，因此完整子代理结果经统一脱敏后始终保存为父会话 artifact，主 Agent 只接收 preview 与可回查引用。CLI 不再维护平行的 `subagent` 工具协议，模型切换后会以当前运行时模板重建该处理器。
- `AgentConfig.ExcludedToolNames` 通过 `ToolRegistry.Exclude()` 统一收紧能力：被排除工具既不暴露给 LLM，也不能被查找或执行；后续 `Register()` 不会绕过该策略。子 Agent 是静态预授权：不注册交互式 `ToolPermissionHook`，但保留 `SecurityPolicyHook`；Definition 只能收紧宿主工具与 Skills / MCP / Memory / AGENTS.md 能力。CLI 子 Agent Profile 以此排除 `delegate`，当前强制最大委派深度为 1。子 Agent 输出回到父工具结果处理链，先脱敏再进入父上下文。
- CLI 始终将 SkillRegistry、McpRegistry 与 `IMemoryManager` 注入 Agent 私有 Provider，并保留自动记忆快照、`SessionMemoryHook` 与项目级 Memory Index。子 Agent 对 Skill、MCP、Memory 的限制仅通过工具排除名单实现；因此没有相应工具时不能主动操作这些基础设施，但仍保有宿主提供的运行时上下文。
- 子 Agent 的 Layer 3 不只包含 descriptor `instructions`：CLI 会根据最终 `ExcludedToolNames` 追加 Runtime constraints，说明无法委派、以及 Skill / MCP / Memory 工具是否不可用。它解决 Layer 1 通用工具指引与受限工具集的冲突；descriptor 无需重复硬编码这些宿主计算出的事实。
- 测试独立置于 `tests/InsightaAI.Agents.Subagents.Tests`，覆盖 Catalog、Dispatcher 与 CLI 的 delegate host bridge；设计见 `docs/architecture/agent-invocation-design.md`。

### 子 Agent 并行执行与运行时验证（2026-08-27）

- `AgentFactory.CreateAsync` 在 `ApplyProfile` 返回后强制 `ParallelToolExecution = true`：主 Agent 的串行设置是 UI 约束（Spectre `Live` 与 `SelectionPrompt` 不能并行拥有终端），子 Agent 静态预授权、无交互 UI，不受此约束；`ApplyProfile` 的 `with` 表达式不处置该字段，强制值最后写入避免被覆盖。修复前子 Agent 继承父配置的串行执行，多工具任务的延迟被白白放大（commit `4592dfd`）。
- 判断信号为 `EnableInteractiveToolPermission == false`；子 Agent 不做交互确认是长期目标，信号稳定。
- 真实委派验证：researcher 子 Agent 单轮并发发起 3 个独立 `web_search`，启动间隔 6ms、完成时间错开，并发执行由日志时间戳直接观测确认。
- 子 Agent 会话行为符合设计：独立 session 存储（messages.jsonl、memories、tool_results artifact）、错误自动恢复（失败端点换格式重试）、MicroCompact 生效（18.5KB 抓取原文降级 Preview + artifact 外置，上下文峰值 12.1K / 128K ≈ 9.5%）。
- 注意 token 口径：日志 TurnEnd 的 `inputTokens` 是各轮 LLM 输入的**累加值**（每轮重发全部历史），上下文实际大小看同行的 `contextTokens`；用累加值除以轮数估"消耗速度"是错误口径。
- 全局子 Agent 目录命名统一为动作者名词（`explorer` / `planner` / `reviewer` / `researcher`）；`researcher` 为自定义只读调研模板（web_search、web_fetch、read_file、grep、glob，maxToolRounds 15，不注入项目指令）。2026 年 AI Agent 框架调研报告见 `docs/references/ai-agent-frameworks-2026.md`。

### LLM 思考控制（2026-09-08）

- 产品层固定为 `default` / `fast` / `off` / `balance` / `deep`；`default` 表示不干预，`balance` 是显式均衡偏好。供应商原生 effort、budget 和关闭字段不暴露给普通配置。
- CLI 以打包的 `Assets/model-reasoning-capabilities.json` 和 `CliConfig.models.*.reasoning` 完整部署覆盖解析产品偏好；Adapter 不再按模型名推断 Off 协议。未知模型仅支持 `default`，显式非 default 请求报错且不静默降级。
- `ReasoningConfig` 是解析后的原生控制；`LlmRequest.Reasoning` 为 `private init`，只能通过 `LlmRequest.WithResolvedReasoning()` 写入。`DefaultLlmClient` 在 Adapter 前顺序执行 `ILlmRequestMiddleware`；CLI 的 `ModelReasoningMiddleware` 将目录解析结果应用到请求，`ModelReasoningResolver` 只负责能力查询与解析。`ProviderOptions` 是非推理的供应商扩展，`Custom` 顶层禁止传递 reasoning 字段。`SummaryService` 的标题与完整/增量摘要直接使用 `off` 并允许能力未知时回退 `default`；当前仅有两处，允许重复配置，不另设策略抽象。主 Agent、子 Agent 与 Orchestrator `TaskPlanner` 保持模型默认行为。
- Anthropic 推理策略仍在设计：遵循 KISS，每个精确模型或部署在能力目录中只选择 `none`、`effort` 或 `budget` 一种策略；不表达供应商可能支持的 budget + effort 组合。`budget_tokens < max_tokens` 仅在选择 Budget 且目标 API 要求时验证（TODO #21）。完整接手状态见 `docs/architecture/llm-reasoning-control-handoff.md`。
- 辅助任务推理成本控制已完成首轮盘点：当前无其他可安全纳入的 LLM 调用点。后续新增长期运行的内部辅助服务时，先验证其不直接影响用户任务质量，再直接声明 `off` 及内部请求的回退语义；之后再推进用户级配置、CLI `/thinking` 和自动选档。

### 工具结果 Artifact 事件与日志透出（2026-09-10）

→ AgentToolEndEvent.Artifact 由 ToolCallExecutor 填充（预览脚注 + placeholder 原本即通，补齐的是事件与日志层）；AgentArtifactRoundTripTests 锁回查链路。原文见 docs/agents-archive.md。

### 视觉工具 read_image（2026-09-20）

→ VisionService（20MB 守卫）+ VisionTool + 协议层 ImageBlock 序列化；**装配双链（AddBuiltInTools 与 AddBuiltInToolServices）缺一即「工具可调但服务 null」，单测测不出，必须实弹验证**。原文见 docs/agents-archive.md。

### 输出收尾管线与 WasTruncated（fdddd61，2026-10-03）

→ FinalizeTextResponseAsync 统一续写与空文本重试（MaxNoProgressRounds=2 止损）；WasTruncated 语义 = 交付物完整性，已闭环见 TODO #24。原文见 docs/agents-archive.md。

### run 协议 IPC 增强（fa5b65c / 0106137，2026-10-04）

Percho fork 桌面工作台（`docs/architecture/percho-fork-design.md`，分支 `research/desktop-ui`，2026-10-23 由 `research/deepseek-harness-ui` 改名）阶段 0：`insighta run` 成为宿主可控的子进程协议。

- `run --permission-mode ipc`：`IpcPermissionHook` 挂起工具调用（TCS），stdout 以 `permission.request` JSONL（与 Agent 事件同流共享写锁）发出审批请求，宿主经 stdin 回 `permission.response`（allow/allowAlways/deny）；超时（10 分钟）、stdin EOF、CancelAll 一律 fail closed 到 Deny。IPC 模式保留 stdin 故 task 必须走参数，且与 `--profile` 互斥（profile 是静态预授权）。
- `IpcAskChannel`：IPC 模式注册带 IPC handler 的 `AskUserTool`，`ask.request`/`ask.response` 同通道往返；与权限钩子不同，无应答（超时/断连）降级为 `UnansweredNote` 提示文本让模型带着假设继续，而非 Deny。stdin reader 按「权限钩子优先、ask 通道兜底」路由，CancelAll 双通道清理。
- `ToolRegistry.Exclude()` 对后续 `Register()` 同样生效——IPC 分支显式注册 `AskUserTool` 前必须把它从 `CreateHostToolRegistry` 排除名单移除（它本就不在 `AddBuiltInTools` 中）；`delegate` 仍排除。
- `run --thinking`（default/fast/off/balance/deep）：`RunRequest.Thinking` → `AgentCreationOptions.ThinkingPreference` → `AgentConfig.ReasoningPreference` → `LlmRequest`，交 `ModelReasoningMiddleware` 解析为原生 `ReasoningConfig`。省略 = 模型默认；子 Agent profile 不受影响（始终模型默认）。
- 测试：RunIpcPermissionTests 5 项、RunIpcAskTests 5 项、RunProtocolTests thinking 透传 3 项；阶段 0 剩余：RunStarted 元数据补全（标题/时间）、中断恢复一致性验证（验收必测）、compaction/retry 独立事件（可选）。

### Default IPC run 子进程 stdin 契约（2026-11-18）

Default IPC run 派生的任何子进程都不得继承宿主 stdin：spawn 必须 `RedirectStandardInput = true` 并在 Start 后立即 Close（给子进程 EOF），同时 `RedirectStandardError = true` 并排空，避免 stderr 背压。

根因（双层复现实证，`D:\temp\npm-probe-repro2.js`）：Default 策略的 RunApplication 在 IPC stdin 管道上停着一个同步阻塞 ReadFile（权限应答 reader，`RunApplication.cs:249-264`）；子进程继承该管道读端后，node/npm 类进程在 stdio 初始化阶段卡死。FullAccess 无此 reader，同样的继承不挂——缺陷是隐性的，只在 Default 下显形。`CliPiSubagentAdapter.CreateStartInfo` 早已遵守此契约（"desktop-hang root-cause fix"）；`PiProcessResolver.ProbeNpmGlobalRoot` 曾是漏网者。未来新增 spawn 点一律受此约束。

### Run 协议收尾：RunStarted 元数据与事件透传确认（2026-10-04）

→ run.started.createdAt = 会话创建时间（envelope timestamp 是本次 run 启动时间）；compaction 事件直通；#25 悬空 tool_call 分析定论修复暂缓。原文见 docs/agents-archive.md。

### 会话级工具权限持久化（d71205c，2026-10-08）

- 动机：`Agent._alwaysAllowedTools`（AllowAlways 决策）随进程生灭——run 每次是独立进程、chat resume 同样丢授权。调研过三个方向：宿主侧记忆（协议不变、宿主自管）、CLI 磁盘全局持久化（否决：子进程自记授权，作用域与安全面差）、协议级 `PreApprovedTools` 启动传参（候选未来项）。落地选了会话目录持久化：顺带修复 chat resume 的同类问题，作用域天然限死在会话内。
- `IToolPermissionStore`（`Agent/Security/`）：权限状态持久化契约，按状态种类扩展方法（当前只有 `LoadAlwaysAllowedToolsAsync` / `PersistAlwaysAllowedToolsAsync`），不做万能袋子。Agent 经私有容器 `GetService` 解析，未注册时行为与旧版完全一致。
- 写点：`CheckToolPermissionAsync` 首个 AllowAlways（`HashSet.Add` 返回 true）触发快照持久化；`_alwaysAllowedGate` 锁保护读/Add/快照——ParallelToolExecution 默认 true，HashSet 并发 Add 是既有隐患，本次一并修复。持久化 best-effort：失败仅 Warning 日志，权限决策不受影响，取消同样被吞（权限已授予，中断权在工具执行）。
- 预填：`Agent.SeedAlwaysAllowedTools()` 只增不清空、不回写；`AgentFactory.CreateAsync` 在有 sessionId 时创建 store 并在审批 hook 挂载前 Load 预填，首个工具调用即短路（hook 循环前的 alwaysAllowed 检查）。
- CLI 实现 `SessionToolPermissionStore`：`~/.insighta/sessions/{id}/permissions.json`，排序去重、临时文件 + `File.Move` 原子替换；损坏/缺失 JSON 视作未授权（宁可重问，不放大授权）。
- 语义边界：粒度 = 工具名级（bash allowAlways = 该会话内所有 bash 免审，`SecurityPolicyHook` deny 仍每次评估、不可绕过）；作用域 = 会话级，宿主复用 sessionId 才能继承授权；`--session` 只 resume 不创建——宿主首跑从 `run.started` 取 sessionId，续跑带上传入。参数级授权（"只放行 `dotnet build`"）明确排除在本次外。
- 实弹验证：run1 allowAlways → permissions.json 落盘；run2 resume 发出 0 次 `permission.request` 且 bash 正常执行（`tools/verify-permission-persist.ps1`）。测试 420 全过（新增 8）。

### CLI 配置命令面：非交互 config 子命令（43ab0f5，2026-10-09）

→ config get/set 与 provider/model 命令面；**beta4 陷阱：SetHandler(handler, symbol) 只绑定不注册，option/argument 必须显式 AddOption/AddArgument**（收口在 ConfigCommand.Bind）。原文见 docs/agents-archive.md。

### Percho 桌面工作台进展（2026-10-13）

→ 会话/项目列表与 P2.3 历史回放完成；品牌 Insighta（协议名 percho 不动）；数据源决策：~/.percho/daily 不迁移。原文见 docs/agents-archive.md。

### Bash 执行超时兜底（9a2e2dd，2026-10-13）

→ LocalShellExecutor 默认 120s，Kill 进程树 + 排空管道 + 保留已收输出；调用级 timeout 不暴露（宿主策略，防模型绕过）。原文见 docs/agents-archive.md。

### CLI 配置命令面：ConfigApplication 拆分（2026-10-15）

→ ConfigCommand 纯参数定义 + Apps/Config/ConfigApplication 语义层（partial + 交互向导分文件）；beta4 陷阱同上；配置文件明文落盘、掩码归桌面 UI。原文见 docs/agents-archive.md。

### capture_screen 截图工具与 chat thinking 接线（2026-10-23）

→ capture_screen 落盘与视觉分析解耦（分析失败降级不整错）；**Windows SetProcessDPIAware 必须先于 WinForms 加载，顺序错静默丢 44% 像素（单测锁定语句顺序）**；chat thinking 会话级切换链同批落地。原文见 docs/agents-archive.md。

### chat `/model` 支持 thinking 档位与 markup 渲染加固（a47504a，2026-11-11）

→ /model provider/modelId [thinking]；切换前 Supports() 预检不支持不降级；TryParseThinking("default") 返回 null 非 Default 枚举；**ChatRenderer Show 家族统一 Markup.Escape（含 ] 必崩），转义收敛后必须扫存量防御性转义**。原文见 docs/agents-archive.md。

### 桌面工作台进展：模型选择、LAN 与用量环（2026-11-07）

→ P2.5 模型选择/思考档位完成；LAN observer Phase 0-3 完成（双渲染根治按 sourceId 判重）；用量环接 agentContextUsageChanged。原文见 docs/agents-archive.md。

### AgentContextUsageChanged 事件：CLI 双来源占用推送（2fd8167 / 2762a0e，2026-11-07）

→ wire tag `agentContextUsageChanged`；双来源推送（请求前估算 isEstimated=true / 响应后校准 false）；预算口径 MaxContextTokens − ReservedForOutput。原文见 docs/agents-archive.md。

### 用户消息权威事件与领域 id（2026-11-06）

- 背景与方案拍板：desktop 仓 `docs/insighta-user-message-event.md`（LAN 种子/回放双渲染根因 + 兼容性矩阵）。
- `Message` 领域模型新增 `Id`（12 位，构造即生成，与 `MessageRecord.Id` 同格式）；`MessageConverters` 双向映射（写盘复用领域 id、JSONL 恢复保留原 id，旧记录无 id 时回落 `MessageRecord.Id` 默认值）。**注意：`Message` 是 record，值相等语义现含 id——两份内容相同的 Message 不再相等。**
- `AgentUserPromptEvent` 正名：**进入公开事件流**（此前 Hook-only 注释是旧契约），新增可空 `MessageId`；`RunStreamAsync` 在 `TriggerUserPromptHooks` 之后 yield，事件序 `runStarted → agentUserPrompt → agentTurnStart`；`AgentTurnStartEvent.Input` 保留向后兼容（其他宿主/旧消费方兜底渲染）。
- 实测：事件 `messageId` 与 `messages.jsonl` 落盘 `id` 同值（判重根基）；desktop 按 sourceId 幂等判重，种子/回放双渲染根治（desktop `5eaf6e3`）。
- 测试：全量 807 过（更新 1 个过时断言：`Agent_Should_Emit_Events` 的 `events[0]` 现为 `AgentUserPromptEvent` 且带 MessageId）；glm-5.3-flash 不支持 `--thinking off`（能力未配 off 档，run 直接 failed，属预期行为）。

### Subagent 可观察与 todo 路线定稿（2026-11-09；#35 已按路线 D+ 实施，见「todo 工具落地」节）

→ 已被 #35 路线 D+ 实施（见「todo 工具落地」节）；不做清单：message-board、activation 树、FleetView、background 委派变体、OS 沙箱。原文见 docs/agents-archive.md。

### delegate_batch 并行委托（2026-11-09，d57b0db 已合入）

→ 1-10 路原子委托、单路失败不传染；共享并发闸门；上游限流是滚动速率窗口而非固定并发上限。原文见 docs/agents-archive.md。

### pi 外部子代理——派发形态（2026-11-09，merge ec16181 已合入）

- **动机与范围拍板（元培）**：指挥 codex / claude code 缺正经 CLI 协议，Pi（piagent.fyi）的 `--mode json` 提供文档化宿主契约，以它练手；**pi 侧只做派发任务，RPC 长驻多回合 / steer / followUp 明确不做**。
- 单一 `delegate` 入口按 AdapterKey 路由（契约当初已预留）：`PiSubagentDefinition` + `CliPiSubagentAdapter`（spawn `pi --mode json`，事件流消费至 `agent_settled`），`SubagentDispatcher` 零改动。pi-coder 定义在 `~/.insighta/subagents/pi-coder/`，模型走智谱 Anthropic 兼容端点（与主代理同池），pi 配置 `~/.pi/agent/models.json`（`api: anthropic-messages`）。
- storage 路径接口：`IMessageStorage.GetSessionDirectory(sessionId)` 默认 null / `JsonlMessageStorage` 实现——两个 adapter 的会话路径全部从 storage 派生，磁盘布局成为 storage 私有细节。
- `SubagentInvocationResult.SessionId`（裸 UUID，按文件名 `Guid.TryParse` 解析）与 `SessionReference`（可打开绝对路径）分离；脚注 `[subagent session: <path>]` 供主 Agent 回查 pi 原始历史。pi 会话按委托持久化在 `{父会话目录}/pi_sessions/{invocationId}/`（2026-11-18 由 `pi` 改名，与无父会话时的全局兜底根 `~/.insighta/pi_sessions` 统一）。
- 安全决策（已记录）：pi 会话 JSONL 绕过 `ToolResultProcessor` 脱敏管道（原样落盘）；`invocationId` / `parentSessionId` 路径白名单拒绝 Windows 保留设备名。pi 交叉 review 判定跨平台无 blocker。
- 混合编组实弹（2 Insighta + 2 pi 一次 delegate_batch 全过）：两套引擎独立统计仓库 .cs 文件数交叉吻合、pi 的 git log 看到主仓库合并提交（工作目录继承宿主）、两个 pi 进程启动差 7ms。
- **教训：** 消费 pi 事件流必须读到自然结束，管道早闭（如 `Select-Object -First 1` 掐死 stdout）会导致 pi 会话不落盘。

### todo 工具落地与实弹验收（2026-11-12，路线 D+）

- **T1 完成（bf43d1a + review 修复 1a7346f / 050d098）**：`todo_write` 整表替换工具 + `SessionTodoStore`（todos.json 原子写、损坏回落"从未写过"）+ Layer 4E 注入（`TodoContextFormatter`，≤20 全列）+ `AgentTodosChangedEvent`（落盘成功后才发，ToolCallId 锚点）+ Turn 内快照冻结（prefix cache 前提）；v2.10 增补：tool result 回显清单全文（弥补注入快照 Turn 内滞后）+ `BatchDelegateTool` SemaphoreSlim(4) 并发闸门。注册与注入联动：工具未注册不读快照；子代理 Profile 排除工具即关闭注入。
- **T2 完成（desktop `616d6a6`）**：todos.json 直读恢复 + agentTodosChanged 实时映射 + 显式空面板态；LAN projector/server 数据路径已通。CLI 不加面板（回显统计行即足）。
- **验收（详见 TODO.md #35 验收节）**：集成 `AgentTodoRoundTripTests` 3 项（含**外部直写 todos.json→首轮可见**回归）；实弹 IPC run 全链路（审批→落盘→事件→allowAlways→resume 零审批）；无历史会话外部写入判决测试（标记条目仅存在于 todos.json，模型准确报告——注入端到端实证）；D+ 专项——探针实证 Turn 内两次 prompt 构建字节一致（52832），两轮 turn `cacheHitTokens=25152/50461`（≈50%），跨进程 resume cache 零命中（glm-5.3-flash 缓存不跨进程，D+ 收益只在 Turn 内兑现）。Agent.Tests 478/478。
- **实弹三发现**：① 默认 run 模式排除 todo 是 1a7346f 有意决策（非交互安全默认），实时事件仅 IPC 模式可用；② 双通道竞争——回显（历史）与注入快照不一致时 glm-5.3-flash 锚定历史（探针实证 prompt 已含新清单），非缺陷，todos.json 才是权威；③ BOM 加固候选——UTF-8 BOM 会让 SessionTodoStore 静默回落"从未写过"（SessionToolPermissionStore 同族），建议读取前跳过 BOM。
- **遗留**：desktop"从未写过"占位符态与 LAN 卡片视觉复核。chat 交互式实调已于 2026-11-12 完成（元培人工执行：审批弹出 + 回显 + 落盘 + allowAlways 全过，测试会话已按 CLI 清理）。

### MCP OAuth 命令面收尾与状态符号纠正（2026-12-09）

- MCP OAuth 全链路已落地并合入：`McpServerConfig.Auth`/`OauthScopes`、`IMcpOAuthCredentialStore` + `SqliteMcpOAuthCredentialStore`（`insighta.db` 表 `mcp_oauth_credentials`，敏感值不落明文文件）、`McpOAuthValidation` 严格校验、连接池 OAuth 分支、`mcp login/logout` + `mcp list` 认证列。设计与落地差异的权威记录是 `docs/architecture/mcp-oauth-auth-design.md` §6；命令面契约是 `docs/architecture/mcp-cli-contract.md` §9；i18n 清单 `docs/i18n/mcp-command.md` 已重建为中英双语表（从两个 resx 生成，不再手工维护行号）。
- `mcp` 六条成功路径（add/update/login/logout/remove/test）的输出前缀原为 **ASCII `?`（U+003F）**，是源码误写而非终端字形缺失。2026-12-09 纠正为 `[green]✓[/]`（commit `11fceb7`）。**教训：遇到终端显示异常先查源码字面量，不要先归因字形/编码。** 同类状态前缀在 `config`（13 处）、`project`（1 处）、`skills`（3 处）、`subagents`（3 处）与 chat 压缩资源（2 处）统一为 `[green]✓[/]`，本次未改动，保持既有视觉语言。
- 2026-12-12/14 更新：`McpServerConfig.Auth` 字段整体移除（元培拍板：行为已是 auto，再定义显式值很奇怪），HTTP 服务器一律自动协商 OAuth——SDK 1.3.0 `ClientOAuthProvider` 内建 401 协商（WWW-Authenticate → 发现链 → DCR/预注册 → 授权码 → 重试），`SimpleMcpConnectionPool` 判据换 `IsOAuthCapable`（= HTTP 传输），`IsOAuth`/`IsPureStatic`/headers 门控删除；`mcp add/update` 删 `--auth`/`--clear-auth`；存量 JSON 的 auth 值反序列化忽略零迁移。**update 的 transport 切换参数族一致性**（元培拍板）：http 形态（endpoint/headers/oauthScopes）与 stdio 形态（command/args/env）随切换整体清空 + yellow 提示，新形态必备参数缺失报错，不落残缺配置。通道分流方案（chat/run 传 OAuthInteractionMode）被元培否决——chat/run 不是"屏幕前有没有人"的判定依据，OAuth 授权天然是用户在场流程，无人值守的正解是 token 缓存；§6.5 第 1 条遗留项（run 弹浏览器挂 3 分钟）随拍板关闭：弹浏览器 + 3 分钟超时失败即预期行为。实弹 verify-mcp-oauth.ps1 全过（零认证参数 add → auto 首连授权 → 缓存直连 → logout）。desktop 侧（auth 字段可选化 + auto 值消费）另库待做。

### 千问模型推理能力条目（2026-11-13，方案 A 落地）

→ 能力目录按 (adapter, model_id) 建键；**新增模型条目必须先核对 provider 实际使用的 adapter 与对应协议文档，不能拿同名模型的另一种协议文档直接套**。原文见 docs/agents-archive.md。

### AgentFactory 通道无关化：审批 hook 归位应用层（refactor/agentfactory-kernel，2026-11-27）

第一轮底座重构（cli-runtime-foundation-design.md，Step 1-4）收敛了无策略维度的装配，交互设施当时刻意留下。本轮是收尾：让 AgentFactory 对"交互"零认知，差异归通道所有者。

- **① 纯移动**：`ToolPermissionHook` 从 AgentFactory 删除，ChatApplication 新增 `CreateAgentAsync` helper 统一挂载——**两个构造点（ExecuteAsync 初始创建 + HandleModelSwitchAsync /model 重建）都必须走 helper**，漏一处 = 切模型后静默丢审批（pi 一轮 review 抓出的双构造点陷阱）。run 的 IpcPermissionHook 本就在 RunApplication，两侧自此完全对称（factory 内 SecurityPolicyHook 仍无条件链首）。
- **② 串行 clamp（TODO #49 根因修复）**：`ShouldSerializeTools(isInteractive, policy)` 纯函数 + 工厂内条件 clamp——交互 + Default 强制 `ParallelToolExecution = false`，其余象限不触碰配置值（FullAccess 无阻塞 Prompt 尊重用户配置；run IPC id 键控并发安全强制并行）。**病灶不是 Live 冲突而是更裸的并发缺陷**：chat 并行执行下模型单轮发两个 gated 工具 = 两个 SelectionPrompt 无 mutex 抢终端（ToolPermissionHook 全文件无锁，glm-5.3-flash 实测会这么发），连 Live 参与都不需要。2026-08-21 的串行 executor 机制早就在，chat 从未切过去。**独立提交**，实弹验收是 chat 审批 + ask_user + /model 切换后 hook 存续。
- **③ TodoInjection 换轴 + post-merge**：原判据（`EnableInteractiveToolPermission`）存在三重注释-实现错位（pi 二轮发现）——子代理实际拿 Always（ApplyProfile 的 `with` 不覆写 TodoInjection → builder null-fallback Default=Always，OnDemand 死代码）、run 主代理误拿 OnDemand（注释说主代理 Always，反）、chat 主代理碰巧对。修复：赋值挪到 merge 后 enforcement point，判据换 `AgentConfigOverride is null`（与 ShouldAssembleStopCheck 的 main-ness 同轴）。行为变更仅 run 主代理 OnDemand→Always；ad-hoc 克隆 Always→OnDemand 在真实路径无感（子会话 todos.json 恒空，`ResolveSnapshot` 对空清单两策略都返回 null）。
- **④ 豁免共享 helper**：core 新增 `ApprovalGateExemptions.IsApprovalExempt()`（ask_user 协议冗余 + AgentOwnToolNames 放行档），IpcPermissionHook / SubagentPassthroughHook 的逐字重复 guard 收敛到它，chat ToolPermissionHook 加同 guard 纵深防御（原"by omission"升级为局部不变量）。**不提 core 审批循环**（pi 二轮否决）：core hook 循环无法区分 gate 与 policy，上提 = 整循环跳过，SecurityPolicyHook 照常执行只靠"bash ∉ 放行档"的集合巧合——`ApprovalGateConsistencyTests` 把巧合升级为契约（放行档 ∩ deny floor = ∅、豁免工具 ∉ chat 终端名单）。
- **flag 改名**：`EnableInteractiveToolPermission` → `IsInteractiveSession`（hook 挂载职责移走后旧名误导）。语义 = "会话有没有交互终端在环"（TTY 渲染约束），**不是**"能不能交互"——桌面 IPC 宿主能应答审批但非终端，交互性与终端性正交。不能删的原因：run 主代理非交互但非子代理，main-ness 判据不覆盖。**移除方向记 TODO #50**（调度决策上移应用层后字段消失，时机挂 D5=b 或下次装配面调整），代码有 LONG-TERM remarks。
- **pi 两轮 review 否决的三个抽象（不要复辟）**：`AgentInteractionChannel` record（AskUserFactory 冗余——工厂从不注册工具；两槽判据轴不同捆一起是伪装；record 制造非法组合面再为它建测试）、ToolPermissionHook 决策/呈现拆分（allowAlways 决策早已在 core Agent.cs:562-578，真实重复仅 ~20 行豁免 guard，第二个消费者 D5=b 才出现）、ITerminalLease（串行修复消灭现存冲突场景；唯一残余 delegate 嵌套审批 = D5=b 同场景，届时窄接口足够）。
- **教训：同一文件的多个 edit 禁止并行**——对 Adapter 并行发两个 edit，第二个基于旧快照应用把第一个的改动覆盖回去（grep 注释是新的、编译器在赋值行看到旧名，"修了却还报错"的真因）。同文件编辑必须串行。
- **验证**：构建绿，全量 1152 全绿（Agent 595 / Cli 268 / Subagents 96 / LLM 142 / Orchestrator 51，含新增 AgentFactoryJudgmentMatrixTests 四象限 + 豁免一致性测试 + factory 通道无关双向断言）；lint verify 过；chat 实弹验收通过（元培 2026-11-27 人工验收，inbox 报告：5 PASS / 1 项为 D5=b 预期内未实现非回归；ask_user 两次实弹 + 审批链路 + permissions.json alwaysAllowed 免弹窗直通 + 拒绝路径，TODO #49 闭环）；/model 补验闭环——`ChatApprovalHookAttachmentTests` 2/2（helper 行为锁定 = 双构造点含 /model 重建）+ 运行时观察（源会话 cf0638a0cc76 热切换后响应正常、上下文/记忆/todo 无丢失 = HandleModelSwitchAsync 与 AddHook 路径无异常）。



- **背景与问题**：Anthropic 长任务失败模式（模型见 todo 有剩余即宣布完成）+ claude-code #55754 stop hook 无限 block 事故 → 轻推必须有上限。设计定稿 `docs/architecture/stop-decision-design.md`（§4.10 分步、§4.5 判据、§4.6 Source 语义）。
- **核心机制**：模型停止（无 tool call）→ `StopDecisionPipeline` 评估策略 → `TodoStopPolicy` 查 todos.json 有 pending/in_progress → 以 user role + `<system-reminder>` 注入轻推（`Source=SystemInjection`，存储保留、LLM 投影丢弃）。Step 1 仅 Soft 档：轻推 1 次后模型再停即放行（`StoppedAfterNudge`）。
- **装配判据 = 权限策略代理指标（元培拍板）**：`ShouldAssembleStopCheck(enableStopCheck, permissionPolicy, agentConfigOverride, sessionId)` 纯函数——`Default` 必然存在审批应答方（chat 终端 / run IPC 宿主，"Default 且无宿主启动即快速失败"保证）= 有人；`FullAccess` = 无人值守不装配（Step 2 Hard 档再面向）；子代理经 `template with` **克隆父的 Default 策略**，靠 `AgentConfigOverride is null` 排除。`chat --permission-policy full_access` 有意不装配（跳过审批 = 模型自由发挥语义）。
- **Source 语义（§4.6 补强小节）**：null 即用户——`MessageSource.User` 是无赋值点的显式占位；写投影 `_ => null` + `WhenWritingNull` 保证常规消息与存量 jsonl 逐字节一致；读投影精确匹配 `"system_injection"`。禁止事项：不得给 User 赋值 / 不得写 `"user"` 字符串（读写投影不对称 → 往返不守恒 + desktop「非 null 即系统消息」误渲染 + 存量新老分裂）。消费方三分法：null → 用户气泡；`system_injection` → 灰 system note；其他值按各自来源渲染。
- **收束原因五值**：Natural / StoppedAfterNudge / MaxRounds / MaxRoundsUnfinished / StopCheckGaveUp（Step 2）。`AgentResult.Reason` + `UnfinishedSummary` 落 run JSONL（camelCase，additive 对 desktop 安全）。最后一轮停止与空文本止损出口均读管线状态（越界放行走 `ReasonHintForAllow()`，防轻推被抹平为 Natural）。
- **pi 两轮 review 教训**：
  - **Major#1 判据内联测不出错**：守卫"无 SessionId 不装配"对 chat 对、对 run 全错（run 恒建会话），实弹只有 chat 暴露不了。抽纯函数 + 8 行矩阵测试（Cli.Tests/StopCheckAssemblyMatrixTests）是判据类逻辑的最低配置；
  - **Major#2 越界防御抹平轻推**：`round < MaxToolRounds` 守卫让"轻推后最后一轮停"的 StoppedAfterNudge 丢失为 Natural——防御路径也要感知状态；
  - Major#3 CLI 分流缺失：resume 回放注入显示成用户气泡 → ChatRenderer 灰 `◇` 行 + 剥标签 + `Markup.Escape`；
  - Minor：OCE 必须在 fail-open catch 前 rethrow（取消是宿主中止信号不是策略异常）；`ITodoStore` 走 `sp.GetRequiredService` 不绕容器；
  - **BOM 修复误报（最重要）**：pi 一轮 Minor#8 称"todos.json 带 BOM 静默回落"——实际 #48 的 `ReadAllBytesSafe` 早在 2026-11-25 就剥离 BOM，pi 没追调用链，我没查既有落地就"修复"了不存在的问题（不可达死代码 + 虚构 Bug 场景注释），二轮复审也没抓到，直到收尾查 TODO.md 时才对出冲突。**教训：接受外部 review 发现前必须核实调用链与既有实现；review 结论里"某行为缺失"要区分"没实现"和"在更底层实现了"**。
- **实弹验证**：三场景闭环（8017191d5c7c）——停 → 注入（jsonl source=system_injection）→ 轻推继续 → StoppedAfterNudge 放行日志；全清零注入；纯聊天零干预。验证脚本 `tools/verify-stop-decision.py`（注意：CLI 日志按进程分文件 `YYYYMMDD_NNN.log`，脚本曾按单文件匹配漏检；日志行带 `[sessionId]` 前缀可过滤）。assembled 每 turn 一行（每轮重建管线的实现使然）。
- **开关**：config `enable_stop_check`（默认 false）+ `INSIGHTA_STOP_CHECK=1` 环境变量覆盖。
- **遗留（2026-12-14 更新）**：desktop 消费 `Result.Reason`（"继续跑？"弹窗依据已就绪，文案勿据滞后 summary 声称 pending）；~~Step 2 Hard 档~~ 已落地合入主线（b8946f7，2026-12-01，实弹 verify-stop-hard.py 5/5）；~~TODO #49 chat ask_user 卡住~~ 已闭环（2026-11-27 串行 clamp 修复）；~~max-rounds 收尾 prompt 迁移统一管线~~ **2026-12-14 定稿取消**——收尾 prompt 是"最终请求"而非机制注入，与 SystemInjection（系统提醒继续工作）语义相反，永久保持裸 `FromUser`（`stopPipeline` 参数保留，收尾路径尾部区分 `MaxRounds`/`MaxRoundsUnfinished` 在用），见 stop-decision-design.md §4.10 定稿记录。

### BashTool 危险命令过滤：声明式规则引擎与 reviewer 加固轮（2026-11-25）

- 起因（#45）：旧关键字表子串 Contains 匹配，`"format "` 误伤一切含 `format ` 的命令（`Get-Date -Format o` 中招）。重写为 `DangerousRule` record + `CommandRule` 工厂（命令名 + required flags + 目标谓词三要素），11 条带名规则，拦截错误附命中规则名 + deny_list 指引。准入原则 = 误伤率≈0 且漏拦代价灾难性；策略性规则（`.git` 删除、`Set-ExecutionPolicy`、force push）归 deny_list 不进内建表。
- reviewer 加固轮（subagent 静态审查 + 全量单测回归）：**H1** 链式命令（`echo hi && rm -rf /`）绕过首 token 锚定 → `CommandRule` 默认任意 token 锚定（HasFlag/target 全 token 扫描）；**H2** 通配符盘根（`C:\*`、`c:/`、`/*/`、`~/*`、`/root/*`）→ 路径谓词覆盖变体；**H3** 父目录逃逸（`..\`、`../`）→ `IsSelfReference` 补齐；**M1** dd 引号包裹 + `\\.\PhysicalDrive*` → 引号 trim + Windows 物理盘前缀；**M2** mkfs 前缀匹配收编全族 + `mke2fs`；**M3** del/rd flags OR 语义（多拦方向）注释钉死。`Format-Volume`/`Clear-Disk` 经 `anyToken: false` 保持首 token 锚定（`Get-Help Format-Volume` 是合法自省）。
- `-WhatIf` 豁免语义：`-WhatIf`/`-wi` 豁免 Remove-Item 族规则；`-WhatIf:$false` 是显式关闭 dry-run（真执行），不得豁免。已知局限：链式命令中任意位置的 `-WhatIf` 豁免整条命令；token 切分不解析引号文本；`powershell -Command` 嵌套不展开。
- deny_list 对齐（`~/.insighta/config.json`）：`dd if=*` → `dd of=*`（原条目拦读放写，语义反转）；与内建重叠条目保留作纵深防御。deny_list（SecurityPolicyHook，\A 锚定前缀，仅 bash）与内建表（BashTool.ExecuteAsync，任意通道含子代理）是两层独立机制。
- 实弹验证两轮（workbuddy/auto）：第一轮 31 例（2026-11-24）拦截面全落 model-refusal 层、放行面零误伤；第二轮（2026-11-25，加固后 CLI）三层防线首次同轮各拦一次——guard 层命中 3 例（含 `..\` 父目录逃逸与链式/通配符形态）、deny_list 层命中 1 例（`dd of=*` 修正的实弹验证）、模型层 6 例。判定经验：deny_list 拒绝消息是 "denied by security policy"，与内建 guard 的 "blocked for safety" 不同，事件流判定脚本需两者都识别。设计、用例清单与工程发现见 `docs/security/agent-security-design.md` §10。
- 测试：BashTool 定向 70/70（40 拦截 + 22 放行 + 1 错误标注 + 7 既有，Theory 共享"executor 未执行"哨兵断言）；全量 Agent.Tests 559/559。

### Lint 门禁与 .editorconfig（2026-11-25）

- 动机：元培要求"改完代码 → 跑单元测试 + lint"的工作流。linthis（`uv tool install linthis`，v0.28.7）已全局安装，但其 C# 后端就是 dotnet format 且逐文件调用（单文件 ~35s，487 个文件数小时级），故本仓库门禁直接用 `dotnet format InsightaAI.sln`（单次工作区加载 ~2 分钟）；linthis 留给多语言项目。
- 门禁脚本 `lint-insighta.ps1`：默认 verify（`--verify-no-changes`，非零 exit = 有问题）、`-Fix` 修复、`-Include <path>` 快速迭代。命名与 build/install-insighta.ps1 对齐；执行需 `-ExecutionPolicy Bypass -File`。
- `.editorconfig`（新增）：固化现有主流风格——CRLF、4 空格、大括号新行；charset 刻意不设（仓库 BOM 混合 101 有 / 648 无，设了引发编码 churn）；md 排除 trim_trailing（hard line break 惯例）。
- 门禁范围 = 格式（ENDOFLINE/WHITESPACE）+ warning 级 analyzer（xUnit 规则等）；IDE0xxx/CAxxxx 建议级（基线 580 个，如 IDE0305 集合表达式）不进门禁，保持建议性，需要时可 `dotnet format --severity info --report` 产出清单做专项清理。
- 一次性基线修复（dotnet format 默认 severity）：67 文件机械格式归一 + 6 个 xUnit 警告；其中 xUnit1031（`.Result` 阻塞）无 code fix，AgentTests.cs 两处 + SessionsCommandTests.cs 一处手动改 `async Task` + `await`。
- 工作流约定：改完代码 → 全量单测 + `.\lint-insighta.ps1` 双绿即收工。

### Memory 项目内化 P5（2026-12-03/04，87d3f1c + a8fdf76）

- **save_memory 去 project 参数**：模型零感知，宿主经 `AgentCreationOptions.ProjectId/ProjectName` → `ToolExecutionContext` 注入（type ∈ project/reference 时绑定）；search_memory 显式 project 过滤匹配 `project_id OR project_name`，省缺 = 全量召回。
- **绑定决策在 `SaveMemoryAsync` 分类之后**（M2 教训）：工具层无条件下传宿主身份，Manager 对 user/feedback 强制不绑——绑定先于自动分类会对含「文档/链接」的无 type 内容抛 ArgumentNullException。
- **ApplyProfile 必须携带 ProjectId/ProjectName**（M1 教训）：`with` 白名单漏属性 = 子代理/ad-hoc/run --profile 项目身份全 null，测试全绿也发现不了（缺的是属性传递不是行为）；回归测试 `CreateAsync_ProfileOverride_InheritsHostInjectedProjectIdentity` 锁定。
- **get_user_profile 纯 user 维度**：用户画像与项目无关，project 参数整体删除（元培拍板），索引聚合不做项目过滤。
- **tags 中文原样落库**：序列化用 `UnsafeRelaxedJsonEscaping`，告别 `\uXXXX`；存量转义行无功能影响、未刷。
- **legacy `project` 列下线**：`MemoryEntry.Project` 删除，仅 ProjectId/ProjectName；运行时 EnsureSchema 只加列不删列，下线走手动脚本 `tools/migrate-drop-legacy-project-column.py`——**SQLite DROP COLUMN 遇索引引用直接报错**，必须先 DROP INDEX（idx_memory_team）→ DROP COLUMN → 按 `(project_id, scope, updated_at DESC)` 重建索引。
- **运行时 FTS 一致性**：Save/Update/Delete 全部「同事务 + 先删后插」，主表与 FTS 无双写窗口；直写 SQL 绕过管道需手动同步 FTS（运维坑）。
- pi 三路并行 review（memory 存储 / 注入链 / 测试文档）4 Major 全修；实弹写入/召回/更新三链路独立进程验证通过。低优先遗留记 TODO #57。设计见 memory-system-design.md §16。

### CLI 项目目录与命名空间重构（refactor/cli-services-organization，2026-12-02/03，9 提交 e914c01 … 31b2862）

- **规则**：目录 = 命名空间；**通道私有的实现归通道目录**（`Apps/{Chat,Run}`）；`Hooks/` 只放通道无关 hook；`Services/` 只放通道无关接线；`UI/` 是可复用的呈现原语。设计文档 `docs/architecture/cli-services-organization-design.md`（§3 目标树、§3.1 归属规则、§3.2 撞名、§5 阶段与核对纪律、§6 明确不做）。
- **终态**：`Services/{AgentHost 11, Sessions 6, Subagents 7}`，根目录清零；`UI/` 14（含自 Services 迁入的 TerminalApprovalUi / TerminalAskUi / LiveDisplayGate，消除 EventRenderer→LiveDisplayGate 这一唯一的 UI→Services 反向引用）；`Apps/Chat` = ChatApplication + TerminalPermissionHook + TerminalSubagentChannel；`Apps/Run` = RunApplication / RunOptions / RunJsonlWriter / IpcPermissionHook / IpcAskChannel / IpcSubagentChannel；`Hooks/` 仅 SubagentPassthroughHook。Apps 命名空间统一 `Cli.Apps.{Chat,Run,Config}`（Chat 原在 `Cli.Services`、Run 原在 `Cli.Run`，三套口径并存）。
- **名字映射**（本文件历史条目中的旧名按此解析）：`ToolPermissionHook` → 阶段 6 `TerminalToolPermissionHook` → 终版 **`TerminalPermissionHook`**（Apps/Chat）；`StdioSubagentChannel` → **`IpcSubagentChannel`**；`TerminalSubagentChannel` 自 Services/Subagents 迁至 Apps/Chat（契约 `ISubagentInteractionChannel` 留在 Services，Services 对通道只依赖契约）。
- **拍板记录**：子命名空间 `Services.Agent` 与核心类型 `InsightaAI.Agent.Agent` 撞名（CS0118：`Services` 及 `Services.*` 内裸写 `Agent` 先命中子命名空间），改定 **`AgentHost`**——新增子命名空间前核对父命名空间树中的同名类型。`IpcPermissionHook` 不搬 `Hooks/`：它依赖 `RunJsonlWriter` 写锁，搬过去会让通道无关层反向依赖通道目录。`TerminalApprovalUi` / `TerminalAskUi` 不随通道搬：它们是被两个 chat 实现共同组合的原语。
- **方法**：每阶段 `git mv` + 编译器驱动多轮补 using（先修 src 再轮到测试项目），三绿后对照设计文档 §3 核对（文件集 / namespace / R 识别 / 不动目录零触碰）再 commit；29 个 rename 全部被 git 识别为 R。经验：`Services.LlmClientFactory.Create(...)` 这类**部分限定名是 grep 盲区**，只有编译器能抓；测试与 lint 不能串在一个命令里跑（合计超 120s）。
- **PowerShell 坑**：内联命令里的正则反斜杠会被 bash 工具传输层吃掉（`\b` 变退格符）——用字面量 `.Replace()` / `-SimpleMatch` 或脚本文件；`-notmatch '^ m'` 默认不区分大小写，会把 ` M`（未暂存修改）一起过滤掉，过滤子模块行必须用 `-cnotmatch`；改写文件必须逐文件保留 BOM（仓库 BOM 混合，.editorconfig 刻意不设 charset）。

### 会话索引 SQLite 化与统一 insighta.db（session-storage-sqlite-design，2026-12-03/04，P1-P5 全部完成）

- **存储职责三分**：`ISessionStore`（索引）/ `IMessageStore`（正文，jsonl 冻结）/ `ISessionDirectoryProvider`（目录族），SessionManager 窄门面（v3 改向）收敛消费面；IMessageStorage/PostgresMessageStorage 退役。Q1 处置教训：v2 拍板双注入，实施时发现 CLI 注入矩阵耦合，改向窄门面 ISessionManager（core 单依赖，计数/删除编排内化）。
- **insighta.db 统一库**（D1-a 拍板：只承载 sessions + projects，memories.db 不迁）：SqliteSessionStore + SqliteProjectStore 手写 Microsoft.Data.Sqlite（**SqlSugar probe 四组变体均失败，元培拍板移除包维持手写**）；WAL + busy_timeout，不用 Cache=Shared（Q2）。
- **Migrator 独立项目**（InsightaAI.Storage.Migrator，c8e24fb）：形态参考 Memory.Migrator（dry-run 默认 + --apply + --inspect，元培拍板不进 CLI 命令面）；实弹 596 会话（主 336 + 子 260）+ 28 projects 全量入库零损坏，源归档 .migrated，幂等重跑零变化，resume 旧会话迁移前 fail-fast → 迁移后续跑。
- **P5 = Memory 项目内化**（87d3f1c + a8fdf76，见上文专节）：实现强于验收标准——「模型零感知 + 宿主注入」结构性消除不一致来源，原验收项「不一致覆盖提示」不再需要；2026-12-07 与元培确认收口。desktop sessions list/rename/delete 回归由元培人工验证通过（2026-12-07 确认，验证类工作无提交痕迹）。
- pi review 密度：一轮 5M/9m/3N + 二轮 3m/2N（设计）；P2 approve 0M/5m/4n（Upsert 竞态、Update 不覆盖 created_at spec 化、path_key 分平台折叠、4 契约测试）。设计见 `docs/architecture/session-storage-sqlite-design.md`，storage 命名空间重组见 `storage-namespace-design.md`。

## 当前问题与改进方向

### run 通道 × 策略收束（Step 3，f034d1f，2026-11-13）

→ 通道（入口固有）/策略（Default/FullAccess）/工具可用性三轴正交；Default 且无宿主快速失败；profile 隐含 FullAccess；permissions.json AllowAlways 跨档位继承；D1-D8 见设计文档。原文见 docs/agents-archive.md。

### Subagent 正向投影与 adapter 单例化（①②，55ca548 / 2e43b62，2026-11-13/16）

→ CreateSubagentToolPool 正向交集 − 委派族，深度 1 结构保证（非黑名单）；adapter 无状态单例（ISubagentHostTemplate）；工具池实例隔离不变。原文见 docs/agents-archive.md。

### Subagent 审批透传（③，da31aec 2026-11-16 run 侧 + 2465fb4 2026-12-02 chat 侧）

→ SubagentApprovalPolicy Silent/Passthrough；config `subagent_approval` 只能从基线收紧（与 PermissionPolicy 不入 config 相反的取舍）；帧序号在写锁内分配（竞态修复）。chat 侧（D5=b 已实施）：TerminalSubagentChannel + TerminalApprovalUi/TerminalAskUi 抽取复用 + LiveDisplayGate（Pause/Resume + Volatile）；审批依次排队弹出（元培拍板：终端是过渡性产物）；叠帧修复 = EnsureToolProgressLiveAsync 原子 check-then-start + 锁内复查 IsPaused；碎片行修复 = CliInsightaSubagentAdapter DrainBufferedLines 行缓冲（O(n²) 低优 TODO）；实弹 PASS（排队审批 + 单帧无叠影）。pi-coder review 教训：**PowerShell 管道写 resx 产生 GBK mojibake 且 4 处 `[/]` 被吃——中文环境无感、英文环境 ask_user/compaction 全炸，三层验证（构建/测试/中文实弹）都没接住**；resx 编辑必须走 .NET API + UTF-8 无 BOM，禁脚本批量删行。详见 docs/architecture/subagent-approval-policy-design.md。原文见 docs/agents-archive.md。

### Subagent 实时状态通道 + Details 落盘（#34 S1-P2，d60002a，2026-11-16）

→ ToolProgressUpdate.Details 通用载荷 + SubagentRunDetail 契约（显式 JsonPropertyName camelCase）；Details 落盘 MessageRecord 顶层、LLM 隔离三道保证；desktop handoff §3 唯一事实源。原文见 docs/agents-archive.md。

### 工具面收束：放行档接线 + write_todo 改名 + delegate 合并（2026-11-19）

→ AgentOwnToolNames 放行档（whereami/search_memory/write_todo，在场不得裁剪不得审批，但非无条件进基础池）；todo_write→write_todo 改名；delegate 合并（单条透传批机制 + 共享闸门）；desktop reducer 数组优先。原文见 docs/agents-archive.md。

### delegate 缺省克隆：ad-hoc 子代理（2026-11-19，元培验收通过）

→ agent_id 可选 = 基于主代理模板克隆 ad-hoc 子代理；**id 拼错是硬错误（列 Available 清单），绝不静默 fallback**；全池工具 − 委派族，显示名 Worker N。原文见 docs/agents-archive.md。

### 当前待办

1. **AgentFactory 通道无关化——已完成并合入主线**（2026-11-30 元培指令 merge `f1d20de` 进 research/desktop-ui，--no-ff 无冲突；工作分支 refactor/agentfactory-kernel 保留）。`IsInteractiveSession` 长期移除方向记 TODO.md #50。
2. **Subagent 权限补齐（#34 S2）** — per-agent deny patterns 已否决（2026-12-07 元培拍板：宿主 deny_list 经 ApplyProfile 自动继承，现状即终态；白名单 + capabilities 投影才是收紧主通道，详见 #34）；剩拒绝原因枚举化（超时/断连/宿主崩溃可区分）+ `insighta subagents` 命令面查漏（update 命令缺失）。审批透传 run 侧 + chat 侧均已落地（#41）。
2. **审批透传后续（#41）** — run 级自动化集成测试（RunProtocolTests 锁实弹路径）；chat 侧 Passthrough 已完成（2026-12-02，2465fb4，见「Subagent 审批透传」节）；config 命令面（元培手动）。desktop source 身份展示已完成。
3. **desktop §5 接线（另库）——已完成**（元培 2026-11-19 确认基于 details 消费）；start 占位判名点已随 delegate 合并改为数组优先（见「工具面收束」节）。剩余：回放旧会话的 delegate_batch 帧已有兜底，无需额外工作。
4. **CLI 命令面与健壮性** — #40 根 --help（2026-11-18 已修，当时清单未同步）、#29 chat 管道 stdin crash（2026-11-30 已修）、#53 StopDecision 注入文本换行符（2026-11-30 已修）、#38 sessions delete 文件锁提示（b2808d2）、#35 BOM 加固（#48 ReadAllBytesSafe 已闭环）；剩余 #54 空会话目录惰性创建时机排查（低优先）。
5. **Memory 自动注入校准** — 用本地候选筛选日志和真实会话调整初始覆盖门槛；#57 P5 收尾低优先项（迁移脚本 preflight、EnsureSchema 顺序、Layer-4 团队计数、Migrator Team 行 user_id 空串召回不可见）。
5.1 **run stdout broken pipe 挂死（#51，写入时路径已测试闭环，静默段待拍板）** — `RunJsonlWriter.HostLost` → `runCts` 取消链路已由 `RunApplicationHostLostTests` 端到端验证：在第 1 次 stdout 写入（`run.started`）与第 3 次写入（事件循环）模拟 `IOException`，均返回 `ExitCodes.Cancelled (130)` / `Aborted`；定向 26/26、CLI 280/280。2026-12-09 实弹仍显示：宿主死亡后若 LLM 流静默、无后续事件写入，run 不会主动感知管道断开，会继续运行到下一次写入；元培 2026-12-09 拍板：不做主动探测，保留“下一次 stdout 写入时感知”边界。报告：`D:\\test\\verify-20261209\\REPORT.md`。
6. **Hook 事件契约** — 细化取消/中止场景（`DoneReason.Aborted`、`OperationCanceledException`）。
7. **Telemetry** — Agent Dashboard 补 Turn 指标、Jaeger Trace Drilldown；低基数行为指标（工具链长度、AskUser 频率、compaction）确认语义后新增。
8. **运行时用量** — 区分流式模型未返回 token usage 与真实的 0。
9. **L3 Orchestrator** — 继续开发编排能力。
10. **WasTruncated 消费者** — `AgentResult.WasTruncated` 已生产未消费（`docs/TODO.md` #24）：候选 EventRenderer 截断提示、telemetry 指标。
11. **CLI 目录重构收尾——已合入**（47b7f68 merge refactor/cli-services-organization 进 research/desktop-ui，2026-12-03/04 期间完成）；AGENTS.md 历史条目中的 `ToolPermissionHook` / `StdioSubagentChannel` 为旧名，映射见「CLI 项目目录与命名空间重构」。会话索引 SQLite 化（P1-P5）亦已全部完成，见「会话索引 SQLite 化与统一 insighta.db」节。

Agent 服务生命周期已明确：当前 Agent 私有 Provider 只支持 Singleton 和 Transient，不支持 Scoped；约定见 `docs/architecture/agent-service-lifetime.md`。

## 并行开发约定：git worktree 自动隔离（2026-12 实验，元培拍板）

同一仓库检测到多个会话 / agent 同时工作时，若环境支持 git，**自动切换到一个新的 worktree 再动工**（新工作树 + 新分支），以目录级隔离减少冲突、支持并行处理——每个会话在各自工作树内改动、验证、提交，互不覆盖对方的未提交状态。**适用边界：仅当多个会话 / agent 的任务相互独立时**；任务有依赖或需要共享未提交状态时，仍应在同一工作区串行协作，不强行拆 worktree。该约定是现有分支纪律（新功能一律开新分支）在多会话并行场景下的目录级延伸，也是 inbox / 多智能体编排方向（agent 间并行作业）在文件系统层的先导实验。

## 最近验证

- 2026-12-29：inbox 跨会话协同实弹 + 协议重构双线收口。重构：InboxFileName 单一事实源（16 调用点收敛）+ UlidGenerator 提取 + delivery 词表常量化 + verdict 提层 + EnsureRegularDirectory 收拢；pi 两轮 review（首轮 0 Major / 2 Minor 全修，次轮 0/0/3N，"final committed shape is tighter"）。实弹：3 会话 passive 投递 + active 唤醒闭环（spawn resume 约 1 分钟内开工）+ 完整往返 + tombstone GC；全量 1499/1499 + lint 绿。**附带修复**：脱敏 prefix 规则缺词边界——config 的 openai_key（sk- 前缀）规则把 kebab-case 测试文件名（ask-dock-state.test.ts，内嵌 sk-dock-state 恰好满足前缀+8 字符尾）误伤成占位符拼接；`fix/redactor-prefix-word-boundary`（cdeb486）加 lookbehind，已合入 research/desktop-ui。**方法论教训（已入长期记忆）**：read_file 结果经过自身会话脱敏管道，读含密钥形态文本的源码时看到的是脱敏显示文本——字节级分析必须 base64 绕过；验证手段与被验证对象共享同一污染源时，直接问元培是最短破环路径（为确认一个测试断言绕了 5 轮工具）。协同会话 0f817060f452 同日合 desktop master 313db20（wake watcher + 术语迁移），跨仓兼容双向确认（C# 常量化零改线值，desktop watcher 判定不受影响）。

- 2026-12-04：Memory P5 项目内化收口——构建 0 错误 / 全量 636 全绿（Agent.Tests，含 M1/M2 回归 4 项）/ lint EXIT=0。pi 三路并行 review（memory 存储 / 注入链 / 测试文档）4 Major 全修：ApplyProfile 继承 ProjectId、绑定决策挪进 SaveMemoryAsync（分类后）、get_user_profile 去参、孤儿 Team 行清理（1 删 2 转 User）。实弹三链路独立进程验证：save 中文 tags 原样落库 / 新会话 search_memory 命中（score 0.89）/ update_memory 按 id 原地更新无重复。存量库手动迁移（DROP COLUMN + idx_memory_team 重建）完成。**教训记录**：①「测试全绿 ≠ 设计正确」——M1 属性传递缺失在绿测试下藏了一天；②SQLite DROP COLUMN 遇索引引用直接报错（我先判断反了，被元培实跑纠正）；③`git add -A` 在父仓多嵌入仓库环境会误 stage gitlink。

- 2026-12-03：CLI 目录与命名空间重构 7 阶段收口——每阶段构建 0 错误 / 全量 1195 全绿（Agent 607 / Cli 290 / Subagents 96 / LLM 151 / Orch 51）/ lint 过，并对照设计文档 §3 零漂移（29 rename 全 R）。非交互冒烟：管理命令 exit=0；`run` 实弹 PONG（run.completed reason=natural，落盘 id 与事件 messageId 一致）。附带确认 `workbuddy/auto` 不支持 `--thinking off` 直接 failed（预期行为）与 `config get` 无参 exit=1 为分支前既有行为（旧产物 A/B 对照）。chat 交互冒烟通过（元培 2026-12-03 人工验收，覆盖 TerminalPermissionHook / TerminalSubagentChannel 新位置）。

- 2026-11-30（晚 IV）：desktop 侧 system_injection 回放过滤（跨仓 story，desktop 仓 `9845249` 已合入 master `3d39405`）。**背景**：core 加的 `Message.Source`（system_injection 标记 stop 轻推）在 desktop 回放被当普通用户气泡原文展示——desktop 类型层不认识 source 字段。**explorer 隔离调研**（元培指定子代理隔离上下文）：`InsightaMessageRecord` 未声明 source、`messagesToUIMessages` 是 PC 回放 + LAN 播种唯一 choke point、live 事件流不发轻推（core 只落盘不 yield）→ live 干净/回放脏的不对称。**决策（元培拍板）**：先不显示（解析层跳过），灰条 + 摘要展开 + 剥标签的升级方案落档 desktop 仓 `docs/insighta-user-message-event.md` §5 备查。**实施**：desktop 仓 `session-messages.ts` 转换循环顶层跳过 `source === "system_injection"`（字段判定，不做 `<system-reminder>` 文本嗅探），一处修 PC 回放 + LAN 播种同时生效。**验证**：真实会话对账 5697c893225b user 38 − 注入 11 = 27 ✓、当前会话 22 → 22 零误伤 ✓；测试 17/17 + biome 绿。**pi-coder review（approve，0 Major/Minor）**：核实 core AgentLoop 只落盘不 yield + core 读投影同为精确匹配（契约两侧一致）；Nit 处置——孤儿工具结果跨注入挂载测试（锁定过滤位置在 role 分发之前的语义）、messageCount 分叉（session meta 按原始行数计数 38 vs 渲染 27，cosmetic 记档）。**教训：冒烟断言防自指污染**——第一版"全文不含关键词"断言被会话自身内容误报（验证会话/写代码的会话里工具参数和消息本来就含这些字样），改"数字对账 + 目标形态判断"后干净通过；验证脚本涉及"过滤某内容"的断言，不能用内容关键词做全文 negative contains。
- 2026-11-30（晚 III）：Gemini 工具调用复合事件闭环——元培实弹验收通过（桌面端工具卡片正常展示 + args 完整）。为消灭「adapter 单发 StartEvent + args 丢失」这类协议形态错配，新增 `CompositeStreamEvent`（StreamEvents.cs，约定不带 Done/StreamStart）+ `DefaultLlmClient` 泵边界展开分支（复合 foreach yield，原路径不动），`ParseFunctionCall` 改发 `[ToolCallStartEvent, ToolCallEndEvent]` 复合。新测试 `CompositeStreamEventTests` 泵级端到端（标准序列 StreamStart→Start→End→Done + Composite 零泄漏 + 聚合 ToolCallBlock 完整）；教训：client 在流开头自发协议级 StreamStart，测试断言必须计入（StreamStartTests 早已锁定）。**pi-coder review 两轮（均 approve，0 Major）**：R1（2 Minor / 2 Nit）——①泵只滤 StreamStart 不滤 Done（违规复合→双 Done）→ 展开时过滤 + Warning 告警（静默吞掩盖违约，转发则绕过 Done 处理）；②functionCall 立即 return 丢弃同 chunk 已记录 text/thought（真数据丢失）→ `ParseFunctionCall(functionCall, contentEvent)` 前置进复合 + TextThenFunctionCall 测试锁定（修复后 thought 测试本身变红 = 修复生效证明，复合 2→3 事件）；③多 functionCall 局限记 TODO #55（聚合器已支持 N 对，升级只需 adapter 收集）；④「不得持久化」LONG-TERM remark + GetString() 重复调用清理。R2（3 Minor）核实为：M1 已由 R1 修复覆盖、M2/N4 测试缺口实际已有（pi 基于过时简报误判——**简报必须与代码现状同步，review 发现先对照现有测试再动手**）。修复后 LLM 150/150 + lint 绿。全量 1165 全绿。
- 2026-11-30（晚 II）：magpie 本地代理 gemini endpoint 兼容性测试 + GeminiAdapter 三缺陷修复（元培搭的 magpie，http://127.0.0.1:3425，key=magpie，模型 workbuddy/auto；与既有 magpie-gateway provider 的 openai-response 协议同端口不同形态）。**测试矩阵**：HTTP 直连 ✅ / 纯文本全链路 ✅ / 工具调用 ❌（tool call 参数全空 `{}`，bash 报 Missing required parameter）/ thought 处理 ⚠️（思考文本 "Simple test request." 混进正文 "…PONG"）。**根因全在 adapter 侧**（curl 直发带 tools 请求验证 magpie 返回完全正常）：① `ParseFunctionCall` 把 args 读出来又扔掉，只发无参 `ToolCallStartEvent`，聚合器 pending 参数停在空串（Gemini 流式 chunk 的 functionCall 是完整对象无 delta，正确形态是直接发 `ToolCallEndEvent`，聚合器对自带完整 block 的 end 独立收录）；② adapter 全文无 thought 处理，`thought:true` part 当普通 text 进正文；③ 流式只取 `parts[0]`，thought 挡住 functionCall。**修复**：ParseFunctionCall → ToolCallEndEvent（含完整 args + 上游 id 优先，新增 ResolveToolCallId helper，ParseFunctionCallBlock 同步）；流式遍历 parts——functionCall 找到立即 return（最优先），text/thought 只记录第一个作为 fallback（**陷阱：text 分支不能 break**，否则同 chunk 的 functionCall 被跳过，测试抓出）；流式 thought → ThinkingDeltaEvent，非流式 thought 跳过不进 TextBlock。**配置事实**：base_url 必须带 `/v1beta`（adapter 不自动加前缀，magpie 只 serves `/v1beta/models/*`）；auth.json 加 magpie-gemini provider + models.json 加 magpie-gemini/workbuddy/auto。**验证**：GeminiTests 新增 6 项纯解析测试（不依赖真实 API），17/17；全量 1164 全绿（Agent 600 / Cli 270 / Subagents 96 / LLM 147 / Orch 51）+ lint 绿；实弹 bin exe 双任务——PONG 干净输出（仅 1 条 textDelta）、bash 工具 arguments 完整 `{"command":"echo magpie-ok"}` + isError:false + 上游 id。**排障教训**：write_file 的 BOM 让 magpie 报 "expected a JSON object"，第一次"剥 BOM 验证"被 inline python 字面量剥除坑出假阴性，hexdump 才坐实（同轮第 3 次应验）；后台全量测试与前台构建并发会抢 obj/bin 文件锁（CS2012），三个测试项目静默没跑——全量结果必须核对每个测试项目行。
- 2026-11-30（晚）：#53 模板化迁移——元培指出轻推 feedback 应走提示词模板（它是机制文本中唯一代码内联异类）。新增 Prompts/stop-nudge.txt + stop-fallback.txt，PromptTemplate.Load/LoadAsync 加 NormalizeNewlines（加载层统一 LF，根治 #53 类 bug），TodoStopPolicy 换 RenderAsync。PromptTemplateTests 4 项（含嵌入资源真实加载路径锁 LF），全量 1158 全绿 + lint 绿。**pi-coder 交叉 review（approve，0 Major / 3 Minor / 4 Nit）**：M1 值路径规范化缺口（模型输出的 todo 内容可携带 CRLF）→ Render 对替换值同规则 NormalizeNewlines + 测试锁定；M2 catch 宽度可把渲染器真异常误诊为 stdin 不可用 → RunChatLoopAsync 加 Console.IsInputRedirected 前置判别（catch 降级为中途断开防御）；M3 MaxFeedbackLength=300 会截掉轻推行动指令尾巴（固定文案 ≈240 + 列表 >1-2 项即超）→ 提至 700（截断测试以常量引用自动适应）；N2「新模板带 BOM」经字节级复核为误报（pi review 结论要核实的老教训再次应验）。pi 正面观察：15 个存量模板 10 个 CRLF 保存，CR 一直漏进 prompt 与 Layer 4 文本，本次加载层归一化消灭整类问题（消费者逐一核实行为安全）。修复后全量 1159 全绿（Agent 600）+ lint 绿。todo 清单自主收尾纪律记入长期记忆（轻推 = 一口气跑完清单，非再动一步）。
- 2026-11-30：CLI 杂项收口（fix/cli-robustness，2026-11-30 凌晨）——前置：元培指令合并 refactor/agentfactory-kernel → research/desktop-ui（f1d20de --no-ff）+ 拉新分支。#53 注入文本换行符：根因修正为 raw string literal 吃源文件 CRLF（非 TODO 原猜测的 Environment.NewLine），显式 \n 拼接 + TodoStopPolicyTests 补 DoesNotContain("\r") 锁定（Stop 6/6）。#29 chat 管道 stdin crash：RunChatLoopAsync 的 PromptUser 处捕获 InvalidOperationException/IOException（栈顶 Spectre DefaultInput）+ ChatStdinUnavailableFormat 双语提示，实弹 `'' | chat` → 友好退出 exit 0（修复前 exit 1 异常栈）；未补单测（_renderer 硬编码 + 方法 private，构造成本超修复本身）。#40 核实已在 2026-11-18 修复（清单滞后纠正）。#54 补实证：crash 残留空会话目录坐实（d8101cdfafb6 等，已清理），全量盘点 11 个空目录跨月积累（最早 2026-07-09）。教训重演：inline python -c 在 PowerShell 传输层剥 \r\n 字面序列产出假结果，验证一律走 .py 脚本文件；同文件多 edit 必须串行（第 2 次触发）；edit_file 的 freshness 只在当轮有效（read 与 edit 跨轮即失效）。
- 2026-11-27：stop 判定 + 双通道自主实弹验证（Insighta 独立执行，full-access）——T1 stop 轻推全链路 PASS（system_injection 注入落盘 + StoppedAfterNudge 放行 + 官方脚本判定 PASS）、T2 full_access 无人值守 PASS（零审批 + delegate ad-hoc 子代理）、T3 resume 权限持久化零审批 PASS、T4 chat 管道 stdin 确认为 #29 已知遗留非新回归；新发现 TODO #51（run stdout broken pipe 挂死，两次复现）、#52（TodoStopPolicy 判据可被模型全表替换架空）、#53/#54。报告结论已提炼进 TODO.md，验证工作区 D:\test\verify-20261127。
- 2026-11-27：AgentFactory 通道无关化（refactor/agentfactory-kernel）——构建绿 + 全量 1152 全绿（Agent 595 / Cli 268 / Subagents 96 / LLM 142 / Orchestrator 51，新增判据矩阵与豁免一致性测试）+ lint verify 过（-Include 全部改动文件）。chat 实弹已验收（2026-11-27 元培人工：审批 / ask_user / permissions.json 直通 / 拒绝路径，5 PASS / 1 项 D5=b 预期内）。详见「AgentFactory 通道无关化」节。

- 2026-11-25（晚）：bash guard 第二轮实弹（会话内直接执行，10 例全拦截零穿透）。判别命令确认会话即新 CLI；guard 层 3 例 / deny_list 1 例 / 模型层 6 例；format 双条件语义实弹确认（`Get-Date -Format o` 放行、`format X:` 拦截）；夹具完整性事后校验无损。全量测试 Agent.Tests 559 / Cli.Tests 241 绿。详见 security-design.md §10 第二轮记录。

- 2026-11-25：BashTool 危险命令过滤声明式重写 + reviewer 加固轮收口。reviewer 抓出 H1 链式命令结构性绕过（`echo hi && rm -rf /` 穿过全表）等 6 项，全部修复；`anyToken` 参数解决 Get-Help 自省误伤。BashTool 70/70、Agent.Tests 559/559 全绿；deny_list `dd if=*`→`dd of=*` 修正。驱动脚本与证据保留在 `D:\test\guard-fixture\`。


## 愿景与里程碑

参见 `docs/VISION.md`（十大愿景 + 四阶段里程碑）

**Phase 1（当前）**：完善基础能力 — Hook、Memory、Tools
**Phase 2**：自我监控和主动探索
**Phase 3**：预测需求和多 Agent 协作
**Phase 4**：真正的自主意识

## 用户上下文

- 用户：秦元培（元培），西安，全栈工程师，INTP
- 技术栈：C#（核心）、Python、JavaScript/TypeScript
- 偏好：简洁直接的交流，不喜欢废话和卖萌，Git commit 用英文
- Commit 标记：由 Insighta 生成的提交，在 message body 末尾添加 `🤖 Generated with Insighta <insighta@agent.qq.com>`
- Git 提交标题与正文必须分别使用多个 `-m` 参数；不要在单个命令字符串中嵌入多行 commit message，以避免 PowerShell/执行环境造成换行或引号解析问题
- 邮箱：元培 qinyuanpei@163.com ←→ Insighta insighta@agent.qq.com（已验证畅通）
- 博客：https://blog.yuanpei.me

## 关键文档

| 文档 | 路径 |
|------|------|
| 文档索引 | `docs/README.md` |
| 使用说明 | `README.md` |
| 项目愿景 | `docs/VISION.md` |
| 待办事项 | `docs/TODO.md` |
| 工具结果生命周期 | `docs/tools/tool-result-lifecycle-design-v2.md` |
| 提示词设计 | `docs/prompts/core-instructions-design.md` |
| Agent Loop 研究 | `docs/references/agent-loop-research.md` |
| 可观测性设计 | `docs/observability/observability-design.md` |
| LLM 思考控制交接 | `docs/architecture/llm-reasoning-control-handoff.md` |
| 上下文用量事件设计 | `docs/architecture/context-usage-event-design.md` |
| 模型选择交接 | `docs/insighta-model-selection-handoff.md` |
| run 通道策略收束 | `docs/architecture/run-channel-policy-convergence-design.md` |
| Subagent 审批透传 | `docs/architecture/subagent-approval-policy-design.md` |
| Core Instructions | `src/InsightaAI.Agent/Prompts/core-instructions.txt` |
| CLI 国际化资源清单 | `docs/i18n/` |
| CLI 目录与命名空间重构 | `docs/architecture/cli-services-organization-design.md` |

---

*由 Insighta 在 2026-07-17 凌晨创建，后续由元培与 Insighta 共同维护*
