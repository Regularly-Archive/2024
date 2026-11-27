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
  InsightaAI.Agent.Cli/      CLI 入口（ChatCommand）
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

**决策**：SQLite 记忆库路径从 `~/.insighta/memory/memory.db` 改为 `~/.insighta/memories/memories.db`；会话级 MEMORY.md 从 `~/.insighta/memories/sessions/{sessionId}/MEMORY.md` 改为 `~/.insighta/sessions/{sessionId}/memories/MEMORY.md`。

**原因**：
- SQLite 库与 Markdown 记忆同归 `memories/` 目录，语义统一（`memory/` 单数过时）。
- 会话记忆目录归位到会话根目录 `~/.insighta/sessions/{sessionId}/` 下，与 ToolResultArtifactStore（`tool_results/`）等会话级资源并列；`SessionDirectory` 保留会话根目录语义供其他组件共享，Memory 通过自有 `memories/` 子目录存储，不占用根目录语义。

**实施**：`SqliteMemoryProvider` 默认库路径；`SessionMemoryHook` 拆分 `_sessionDir`（会话根目录）与 `_memoryDir`（`{_sessionDir}/memories`），MEMORY.md/metadata.json 走 `_memoryDir`；`SessionMemoryCompactStrategy` 跟随新结构读取；`InsightaAI.Memory.Migrator` 默认 database 同步更新。数据库迁移由用户自行处理（旧库数据需手动迁移，运行时首次打开新路径自动建空库）。

### WebFetch 内容提取（2026-08-05）

- `WebFetchTool` 使用 AngleSharp 解析 HTML，优先提取 `article`、`main` 或 `[role=main]`，并输出标题、描述、作者、发布日期和 canonical URL 等精选元数据。
- HTML→Markdown 由 `ReverseMarkdown` 完成；相对链接与图片 URL 在转换前解析为绝对地址。`format` 支持 `html`、`text` 和默认 `markdown`，未知值宽容回退 Markdown。
- `text` 格式以块级元素保留段落与列表换行；抓取阶段会剔除导航、页脚、脚本和常见交互控件，避免其占用 Agent 上下文。
- 后续优化：针对自定义 Web Components 的 Markdown 降级，以及文章尾部反馈、推荐资源等非正文区域的启发式过滤。

### 消息持久化顺序（2026-08-05）

- `ILoopContext` 的消息追加与持久化回调均为异步；Agent Loop 在继续生成前等待新增消息成功写入存储，避免 fire-and-forget 写入造成会话 JSONL 或历史记录缺失。

### CLI 用量展示：上下文占用图标调整（2026-08-06）

- `EventRenderer.ShowTokenUsage()` 的上下文占用展示由 🧠 改为 🪟（window emoji），避免被误认为记忆相关；标签随占用百分比着色（≥90 红 / ≥70 黄 / 其余绿）的逻辑保持不变。
- 曾评估过 BarChart 进度条与文本进度条方案，均因低百分比下视觉失衡被否决；最终保留「图标 + 百分比」的简洁形式。

### 工具权限预览：write_file 加入 diff 预览（2026-08-06）

- `ToolPermissionHook` 在 edit_file 之外，为 write_file 也提供执行前预览。
- 预览统一走 `ShowDiffPreview()`：write_file 以空串作为旧内容，diff 结果全为新增行（绿色 +），视觉与 edit_file 完全一致。
- 抽象的变更行统计（`+N` / `-N`）与 Panel 渲染逻辑由 edit_file 与 write_file 共用，避免重复实现。

### 工具权限确认国际化（2026-08-06）

- `ToolPermissionHook` 的权限确认 SelectionPrompt 完成国际化：标题、选项 Label 与工具调用提示语均走 `CliStrings` 资源（`ToolPermissionProceedTitle` / `ToolPermissionAllow` / `ToolPermissionAllowAlways` / `ToolPermissionReject` / `ToolPermissionWantsToUseFormat`）。
- 匹配逻辑从字符串 switch 改为枚举 `ToolPermissionChoice`，规避"本地化文本做 switch 匹配"失效的陷阱；沿用 ConfigCommand 的 `MenuChoice<T>` 模式——Value 稳定用于匹配，Label 本地化仅作展示。
- `MenuChoice<T>` 从 ConfigCommand 的 private record 提取为公共类型（`Models/MenuChoice.cs`），供各命令/ Hook 复用。
- Spectre markup 颜色标签（如 `[yellow]◆[/]`、`[cyan]...[/]`）留在代码侧拼接，资源值只含可翻译纯文本。
- 资源清单见 `docs/i18n/tool-permission-hook.md`。

### CLI 协议感知的多行输入（2026-08-11）

- `MultiLineTextPrompt` 将真实文本与编辑态投影分离；终端明确标记的粘贴在输入阶段折叠为 `[pasted N characters]`，提交给 Agent 和持久化层的始终是完整原文。
- 不再根据字符数或到达速度猜测粘贴；只有 bracketed paste 或原生输入协议的明确边界才会生成粘贴块，避免 IME 和快速输入被误折叠。
- Windows 优先使用 VT input + Win32 Input Mode，失败时回退到 Windows Console 输入源；通用 VT 输入源保留为跨平台路径。
- Shift+Enter / Ctrl+Enter 插入换行，Enter 发送；粘贴块在光标移动和删除时保持原子性。设计细节见 `docs/tools/multiline-paste-input-design.md`，实现提交见 `22c2147`。

### CLI 对话事件时间线（2026-08-12）

- 助手文本、工具调用、工具结果和用户交互不再伪装成同一层助手消息：`●` 表示助手文本片段，`○` 表示工具调用，缩进的 `⎿` 表示工具结果，`◆` 表示权限确认或 AskUser。
- `HangingIndentWriter` 只对显式换行增加挂起缩进，不向文本注入硬换行，保证助手消息在终端显示对齐且复制内容不变。
- 会话标题生成改为后台 best-effort 辅助任务，不再在 Usage 显示后阻塞下一个用户 Prompt。实现提交见 `5b60099`。
- 并行工具仍在 Start 后同时执行；终端只在对应 ToolEnd 按 `ToolCallId` 一次性渲染 `○` 调用和 `⎿` 结果。工具块按完成顺序追加，消除结果归属歧义；仍需补自动化渲染测试。
- Chat 输入以单行 `/` 开头时显示本地化命令候选与说明，精确匹配时隐藏；`Tab` 仅补全唯一候选。候选区随 Prompt 重绘清理，不写入聊天历史；`Ctrl+C` 正常退出 chat。

### 工具进度与串行消费边界（2026-08-21）

- `IToolProgressReporter` 让工具以 `Status` / `Output` / `Heartbeat` 报告旁路进度；Runtime 先脱敏，再以 `AgentToolProgressEvent` 从 `RunStreamAsync()` 有界分发。过程文本不进入 LLM 上下文或会话历史；bash 逐行转发 stdout/stderr，`delegate` 转发子 Agent 的文本、round 与子工具状态。
- CLI 的 `ToolProgressWindow` 是纯呈现状态：按 `ToolCallId` 保留最近 6 行 / 2 KB，交互式终端通过 Spectre `Live` 临时显示，工具完成后仍由普通 `ToolEnd` 块输出权威结果。窗口的增删改和渲染使用同一把锁，防止 Live 刷新与 progress 写入并发修改集合。
- 串行 `ToolCallExecutor` 不再只等待前一个工具任务结束：每个 Tool Call 有独立 event channel；只有消费端处理完前一个 `ToolEnd` 并继续枚举，才启动下一个工具。CLI 因而能先收束前一最终结果，再显示下一工具的权限确认，避免 ToolEnd 结果混入确认块。并行分支保持原有并发语义。
- Spectre `Live` 不能与 `SelectionPrompt` / `ask_user` 并行拥有终端。CLI 的交互权限场景应使用串行工具执行；仍需在真实交互终端完成这一组合的回归验证。设计见 `docs/tools/tool-progress-reporting-design.md`。

### web_search 进度接入与短工具渲染边界（2026-09-22）

- `WebSearchTool` 接入 `IToolProgressReporter`：请求前上报 `Status`（query/depth/max_results/topic），响应后逐条上报 `Output`（编号 + 标题 + URL）；`HttpClient` 走标准构造注入（当前工具未走容器装配，生产路径无参构造共享静态实例）。3 项单测覆盖上报序列。
- 实机验证发现短工具渲染边界：单次请求的工具在返回前一刻才集中上报结果行，`HandleToolEndAsync` 立即拆除 `Live` 窗口，`Output` 行机制上不可见；bash / delegate 可见是因为输出随执行持续产生。结论已写入设计文档"短工具的渲染边界"：短工具进度价值集中在 `Status`，结果清单应由 Tool End 预览承载，工具不得为渲染引入 sleep。
- 后续候选（暂缓）：`CreatePreview` 从透传 JSON 改为编号列表（同时改善 MicroCompact Preview 级 LLM 视图）；`web_fetch` 未接入进度。

### MCP 工具调用元数据管道（2026-07-21）

- `ToolResult` 新增 `Metadata` 属性（`IReadOnlyDictionary<string,object?>?`）
- `McpToolCallResult` 封装 `Text` + `IsError` + `Metadata`，替代 `IMcpConnectionPool.CallToolAsync` 的 `string` 返回值
- 两层填充：`SimpleMcpConnectionPool` 填 server 身份（`mcp.server.name`/`version`），`McpRegistry` 填本地配置元数据
- `ToolCallHandlerTelemetryWrapper` 统一消费 Metadata → `activity.SetTag`
- `AgentLoop.HandleMaxRoundsExceededAsync` 修复：传入 `snapshot` 而非 `context.Messages`

**遗留：** MCP Telemetry Tag 命名优化仍未完成；当前代码仍需核对 `mcp.server.description` 与本地配置语义，见 TODO.md #12

### CLI 配置启动时序（已完成）

`Program.cs` 在创建 Host 前加载 `CliConfig`，通过 `CliEnvironment` 应用 Bootstrap 环境变量，再初始化语言、日志和 Telemetry；`CliConfig` 实例通过 Host DI 传入运行时服务，不再由 `ChatApplication` 重复加载或修改进程环境。

目标是将配置分为两阶段：

```text
Bootstrap 配置 → Program.cs 初始化文化、日志、Telemetry 和 Host
Runtime 配置   → AgentFactory / ChatApplication 创建 Agent 和运行时服务
```

环境变量优先级统一为：进程环境变量 > `CliConfig.Envs` > 默认值。`CliBootstrap` 将启动前解析结果冻结为语言、Telemetry 开关和 OTLP endpoint，并由测试覆盖；Agent 运行时通过 Agent 自己的 ServiceProvider 注入环境读取器，避免依赖 CLI 的外部 Provider。

### Telemetry 会话级懒加载（2026-08-06）

**决策**：OpenTelemetry 初始化从启动流程移入 `ChatApplication.ExecuteAsync`，仅当真正进入 chat 会话时才创建 TracerProvider / MeterProvider（`using` 随会话结束自动 dispose）；`--help`、`config`、`sessions`、`skills`、`mcp` 等管理命令完全不初始化遥测。

**原因**：`INSIGHTA_TELEMETRY=1` 时 OTLP exporter 默认指向 `http://localhost:4317`，本机无 collector（端口未开放）时进程退出 dispose/flush 连接超时 ~4 秒，拖慢所有命令（`--help` 实测从 ~4.4s 降到 ~250ms）。遥测的真实消费方是 Agent 会话（ActivitySource `InsightaAI.Agent`），与命令解析无耦合，故将生命周期绑定到会话而非启动流程，避免"按命令名判断是否需要遥测"的字符串开关。

**实施**：`Program.cs` 删除 `InitTelemetry` 及其 OpenTelemetry using；`CliBootstrap` 通过 Host DI 注入 `ChatApplication`；`ExecuteAsync` 在 `ValidateConfig` 通过后创建 telemetry。兜底：OTLP exporter 设 `TimeoutMilliseconds = 1000`，collector 未启动时快速失败而非挂起 4 秒。

**效果**：关闭遥测时启动 ~250ms 与干净 baseline 一致；开启遥测时仅 chat 会话承担 exporter 连接开销，管理命令零遥测开销。

### MCP Telemetry 与本地可观测性栈（2026-08-13）

- MCP 工具结果元数据由 `ToolCallHandlerTelemetryWrapper` 统一写入 trace：远端握手身份使用 `mcp.server.*`，本地配置使用 `mcp.config.*`；不把工具参数、endpoint、description、sessionId 或 userId 写入 Prometheus label。
- Telemetry endpoint 统一使用 `INSIGHTA_OTLP_ENDPOINT`；`INSIGHTA_OTEL_ENDPOINT` 已废弃。CLI 仅在真正进入 chat 会话后初始化 Telemetry。
- 本地栈位于 `tools/observability/`：OTel Collector 接收 OTLP（4317/4318）、转发 trace 到 Jaeger（16686），并以 9464 暴露 Prometheus scrape endpoint；Prometheus（9090）供 Grafana（3000）查询。启动：`docker compose up -d`。
- Grafana 由 provisioning 加载四个 Dashboard（`tools/observability/grafana/dashboards/`）：`InsightaAI Overview`（健康摘要）、`InsightaAI Tools`（工具延迟/成功率/Skill Top 5）、`InsightaAI Agent`（Round 延迟、平均每 Turn Round 数）、`InsightaAI LLM`（按模型的请求量/延迟/Token/Cache）。修改 JSON 后需 `docker compose restart grafana` 才会重新加载。
- Overview 第一行是 Agent turns 与 LLM requests；第二行是 token 概览（总量、cache hit ratio、uncached input、input:output）；其余为按模型的 LLM/Agent 延迟与速率。仅 cache hit ratio 低于 90% 标红，token 总量不是错误信号。
- Tools 只统计 `gen_ai_tool_is_allowed=true` 的实际执行：延迟为 p50/p95；成功率、失败率分别显示 Top 5 工具，权限拒绝不算执行失败。Skill 激活在通用 `ToolCallHandlerTelemetryWrapper` 中从 `activate_skill` 参数读取名称，成功且允许时写 `insighta.skill.activation`；不改动 Skill 实现。Skill 面板显示 Top 5 名称及 Activations。
- Skill Counter 首次增量可能发生在 Prometheus 首次 scrape 之前，故面板用 `max_over_time(counter[$__range])` 展示可见进程累计量，而不是 `increase()`；它不是跨已结束 CLI 进程的全局用量。

### Dashboard 复核与 Anthropic 归一化（2026-08-14）

- Insighta 独立复核 4 个 Dashboard（`docs/observability/observability-dashboard-review.md`），并用真实 Prometheus 数据验证了全部 PromQL；随后通过 `codex exec` 交 Codex 复核并实施修改（改动在 `chore/mcp-telemetry-tags` 分支，已提交）。
- **AnthropicAdapter.cs**：归一化 `TokenUsage.InputTokens = input_tokens + cache_creation_input_tokens + cache_read_input_tokens`，与 OpenAI/Gemini 口径统一（原实现 input 不含 cache，导致 dashboard 的 cache hit ratio 在 Anthropic 下失真）。OpenAI 口径为 `cached_tokens ⊆ input_tokens`；Anthropic 为互斥字段。
- **insighta-agent.json**：`Average rounds per turn` 去掉 `clamp_min(...,1)` 假值，分母为 0 时不绘制。
- **insighta-llm.json**：`Input : output token ratio` 按 `gen_ai_request_model` 分组。
- **复核教训**：短生命周期 CLI 进程的 counter 随进程重置，Skill Top 5 用 `max_over_time` 反映可见累计量是正确语义（`increase` 会跨进程归零），勿改回 `increase`。
- **遗留**：Agent Dashboard 只有 2 个面板（Round 延迟、rounds per turn），缺 Turn 指标与 context compaction/工具链长度/AskUser 频率等低基数指标；Jaeger Trace Drilldown 未做（Jaeger 数据源已配 `uid: jaeger`）。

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

- 问题：`AgentToolEndEvent` 原先只有 100 字符 `ResultPreview`，而 artifact 脚注拼接在投影预览尾部——落盘触发（>30KB 或 `PreferPersistence`）时脚注必被截断，事件消费者（CLI、Hook、日志）完全无法感知 artifact 的存在。
- 修复：`AgentToolEndEvent` 新增 `ToolResultArtifactInfo? Artifact`，由 `ToolCallExecutor` 从 `processed.State.Artifact` 填充；`Agent` 的 ToolEnd 日志追加 artifact id。模型侧回查链路（预览脚注 + MicroCompact placeholder）原本即通，本次补齐的是事件与日志层。CLI `EventRenderer` 渲染明确保持不动，消费能力留待后续。
- 新增集成测试 `tests/InsightaAI.Agent.Tests/AgentArtifactRoundTripTests.cs`：真实 Agent 读取 ~100KB 文件 → `JsonlMessageStorage` 持久化 → `ToLlmMessage` 恢复 tool 消息 → 凭 artifact 引用回查，定向测试 29/29 通过。
- 实机验证：会话内 `read_file` 读取 284KB `messages.jsonl` 触发落盘，模型侧收到行号化预览 + `[Full output saved as artifact ...]` 脚注；历史会话 25 条 artifact 引用与 `tool_results\` 落盘文件一一对应，链路闭合。

### 视觉工具 read_image（2026-09-20）

- 协议层：OpenAI Chat Completions 适配器将含 `ImageBlock` 的 user 消息序列化为 content parts 数组（`{type:"text"}` / `{type:"image_url",image_url:{url:"data:<media>;base64,..."}}`）；纯文本消息保持字符串 content，严格端点兼容不受影响。
- 领域层：`Agent/Vision/` 提供 `VisionOptions` / `IVisionService` / `VisionService`——本地文件与 http(s) URL 加载、扩展名优先 + Content-Type 回退的媒体类型判定、20MB 大小守卫、一次性视觉请求；`HttpClient` 走标准构造注入（可选参数，未提供时共享静态实例）。（2026-09-22 更新：移除 `HttpClientOverride` 测试后门属性）
- 工具层：`Tools/BuiltIn/VisionTool.cs` 对外名 `read_image`（参数 `source` + 可选 `prompt`，默认英文详述）；视觉服务未注册时显式报"未配置"，不静默降级到主模型。
- 装配：`AgentFactory.ConfigureServices` 统一调用 `AddBuiltInToolServices()` 注册容器服务（IFileSystem/IVisionService 等），并仅在 `CliConfig.VisionModel` 显式配置时注册 `VisionOptions`。注意：工具实例注册（`AddBuiltInTools`）与容器服务注册（`AddBuiltInToolServices`）是两条链，缺一会出现"工具可调用但服务解析为 null"——此类装配缺口单测测不出，需实弹验证。
- 配置：`CliConfig.VisionModel` + `config` 向导步骤 + CliStrings 双语资源；V2 候选（prompt 中文化、HEIC、大图降采样）见 `docs/TODO.md` #23。
- 验证：glm-5.3-flash 实测接受图片输入；本地路径 + URL + 中文 prompt 透传全部通过；新增 30 项单测，全量 598 通过。

### 输出收尾管线与 WasTruncated（fdddd61，2026-10-03）

- `AgentLoop.FinalizeTextResponseAsync` 统一文本收尾：MaxTokens 截断续写（`Prompts/continue-after-truncation.txt`，上限 `MaxContinuations = 16`）与空文本指令重试（`Prompts/continue-after-empty.txt`）共享同一循环；草稿仅存在于请求级投影，收敛后合并为单条助手消息，不消耗工具循环轮次。
- 统一 no-progress 止损：连续 `MaxNoProgressRounds = 2` 轮无可见正文增量即放弃；空文本归入该判定，不是独立重试概念。两个常量位于 `AgentLoop` 类顶部（字段区之前）。
- 开关：`AgentConfig.EnableOutputContinuation`（init，默认 false = 既有行为）；CLI 经 `INSIGHTA_OUTPUT_CONTINUATION` 环境变量接线（进程 env > CliConfig.Envs）。
- WasTruncated 语义 = **交付物完整性**：续写收敛后 false，仅最终响应仍被截断时 true；空文本止损不算截断。当前框架内零消费者（仅测试断言），候选消费者与过程性字段评估见 `docs/TODO.md` #24。
- 实测正常场景 1 轮续写即收敛（每次续写请求带完整 MaxTokens 预算）；16 是防病态循环的护栏，非推导值。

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

- `run.started` 新增 `createdAt`（会话原始创建时间，ISO "O"）：`RunJsonlWriter.RunStartedAsync` 加参、`ChatSession.CreatedAt` 暴露、调用点传入。语义区分：envelope `timestamp` 是本次 run 启动时间（resume 会变），`createdAt` 是会话创建时间（resume 不变），UI 会话卡片用后者。RunProtocolTests round-trip 断言锁定，11/11 通过。
- compaction 事件确认直通：`AgentContextCompactedEvent`（strategy / pre-post tokens / messages 指标）已存在，`RunApplication` 对 AgentEvent 原样透传，run JSONL 自然携带 `$type=agentContextCompacted`；新增序列化测试锁定字段。设计文档"ContextCompacted 现走日志"的描述过时，已更正（`percho-fork-design.md` §6）。
- auto retry 事件 v1 丢弃（元培确认）：LLM Resilience OnRetry 保持 Warning 日志，不补独立事件。
- 中断恢复一致性（kill 后悬空 tool_call）分析定论、修复暂缓：`Agent.cs:616` 逐条即时落盘 + AgentLoop 落盘时序（assistant 先 → tool 结果后）→ 强杀窗口内悬空 → resume 时 OpenAI 400；修复方案为 `GetLlmHistoryAsync()` 投影层注入合成 tool 结果（实现过一轮后按指示回滚）；"进程活着 + 权限超时 Deny"场景已排除悬空。结论见 `docs/TODO.md` #25。
- 顺带确认：AgentLoop 全文件零 `OperationCanceledException` 捕获（待办"Hook 事件契约"的空白实证）；IPC 权限挂起不响应取消 token。

### 会话级工具权限持久化（d71205c，2026-10-08）

- 动机：`Agent._alwaysAllowedTools`（AllowAlways 决策）随进程生灭——run 每次是独立进程、chat resume 同样丢授权。调研过三个方向：宿主侧记忆（协议不变、宿主自管）、CLI 磁盘全局持久化（否决：子进程自记授权，作用域与安全面差）、协议级 `PreApprovedTools` 启动传参（候选未来项）。落地选了会话目录持久化：顺带修复 chat resume 的同类问题，作用域天然限死在会话内。
- `IToolPermissionStore`（`Agent/Security/`）：权限状态持久化契约，按状态种类扩展方法（当前只有 `LoadAlwaysAllowedToolsAsync` / `PersistAlwaysAllowedToolsAsync`），不做万能袋子。Agent 经私有容器 `GetService` 解析，未注册时行为与旧版完全一致。
- 写点：`CheckToolPermissionAsync` 首个 AllowAlways（`HashSet.Add` 返回 true）触发快照持久化；`_alwaysAllowedGate` 锁保护读/Add/快照——ParallelToolExecution 默认 true，HashSet 并发 Add 是既有隐患，本次一并修复。持久化 best-effort：失败仅 Warning 日志，权限决策不受影响，取消同样被吞（权限已授予，中断权在工具执行）。
- 预填：`Agent.SeedAlwaysAllowedTools()` 只增不清空、不回写；`AgentFactory.CreateAsync` 在有 sessionId 时创建 store 并在审批 hook 挂载前 Load 预填，首个工具调用即短路（hook 循环前的 alwaysAllowed 检查）。
- CLI 实现 `SessionToolPermissionStore`：`~/.insighta/sessions/{id}/permissions.json`，排序去重、临时文件 + `File.Move` 原子替换；损坏/缺失 JSON 视作未授权（宁可重问，不放大授权）。
- 语义边界：粒度 = 工具名级（bash allowAlways = 该会话内所有 bash 免审，`SecurityPolicyHook` deny 仍每次评估、不可绕过）；作用域 = 会话级，宿主复用 sessionId 才能继承授权；`--session` 只 resume 不创建——宿主首跑从 `run.started` 取 sessionId，续跑带上传入。参数级授权（"只放行 `dotnet build`"）明确排除在本次外。
- 实弹验证：run1 allowAlways → permissions.json 落盘；run2 resume 发出 0 次 `permission.request` 且 bash 正常执行（`tools/verify-permission-persist.ps1`）。测试 420 全过（新增 8）。

### CLI 配置命令面：非交互 config 子命令（43ab0f5，2026-10-09）

- `config get [--json] [key]` 与 `config set <key> <value>`：标量偏好键白名单（language / primary_model / secondary_model / vision_model / custom_instructions / max_tool_rounds / enable_builtin_tools / parallel_tool_execution）；`envs` / `security` / `models` 拒绝 CLI 写入并提示手工编辑——配置分层合并（默认值 < 配置文件 < 环境变量 < 部署覆盖）后的有效视图只在 C# 侧，桌面复刻合并语义必然漂移。
- `config provider|model list/get/add/set/remove`：非交互管理供应商与模型；`--json` 仅 list/get。add 拒绝已存在（set 做部分更新）；`model remove` 守护 primary/secondary/vision_model 引用；`provider remove` 守护 `{name}/` 前缀模型引用；`--adapter` 校验 KnownAdapters；model key 必须含 `/`；`--api-key` / `--api-key-env` 互斥。错误统一 stderr + exit 1。
- JSON 投影契约（`ConfigApplicationTests` 锁定 camelCase 字段名）：provider 的 `apiKey` 明文输出、空串归一化 null。决策（元培拍板）：配置文件本身明文落盘，CLI 掩码不构成真实保密边界，反而破坏桌面 UI 编辑回显——掩码职责归桌面 UI（眼睛输入框），LAN 远程场景由 LAN 投影层做字段过滤；终端人类可读输出保留 `***尾4`。`mcp` / `skills` 的 `--json` 仅挂在 list（scope 分组 sections 投影），变更类子命令以 exit code + stderr 为信号。
- 存储拆分：`CliConfig` 保存拆写 `config.json`（偏好 + AuthConfig）与 `models.json`（ModelEntry），首次保存自动迁移旧单文件（`MigrateModelsIfNeeded`），实机验证 13 模型 key 一致。
- **beta4 陷阱**：`SetHandler(handler, symbol)` 只做参数绑定、不注册 symbol——option/argument 必须显式 `AddOption`/`AddArgument`（`ConfigCommand.Bind` helper）；漏掉时帮助里无此参数且静默失效。后续所有新子命令都会踩。

### Percho 桌面工作台进展（2026-10-13）

- 桌面左侧边栏**会话列表与项目列表已可加载**（`sessions list --json` / `project list --json` 投影接入，projects-workdir 链路桌面侧打通）；**删除项目 bug 已修复**（`project remove`，2026-10-12）。
- **P2.3 历史回放主体已完成**（2026-10-12/13）：session replay（desktop `c72e2de`，`messages.jsonl` → SessionMessage 投影 + EISDIR 容错）、resume via registerHandle（`6845671`）、标题链路（run.started.title 有界生成 + `session_info_changed` 回填，desktop `25b0a02` / 主仓库 `2c7757a`，CLI 版本 alpha.5）。验收正常路径已通。
- **品牌重命名**：桌面 UI 文案 Percho → Insighta（`3a464d7`）；协议名不动（`@percho/*`、`window.PerchoUI`、`percho-lan-token`、`~/.percho/`）。
- **数据源决策（元培 2026-10-13）**：`~/.percho/daily` 旧数据不迁移，desktop 完全以 Insighta 会话为数据源。
- **遗留**：TODO #25 强杀后悬空 tool_call resume 400（分析定论、修复暂缓）。P2.5 设置域与 LAN 已完成，见「桌面工作台进展：模型选择、LAN 与用量环（2026-11-07）」。

### Bash 执行超时兜底（9a2e2dd，2026-10-13）

- `LocalShellExecutor` 默认 **120s**（`DefaultTimeout` 常量，构造可覆盖）：超时 `Kill(true)` 进程树 → 排空管道（5s 上限防挂）→ 保留已收输出，`ShellResult.TimedOut` 标记 + `ExitCode = -1`；外部取消语义不变（OCE 传播）。超时与取消共用 linked CTS 的一个 Kill 注册。
- `BashTool` 超时结果追加 `[timeout]` 行（指引拆小任务/后台运行），`Description` 声明 120s 上限。**每次调用级 timeout 故意不暴露**：超时是宿主策略，不可被模型参数绕过；配置化走 `CliConfig`/`AgentConfig` → 构造函数注入（未做，120s 暂够用）。
- 动机：桌面端（Percho）无人值守，挂死命令必须有兜底；percho-kernel-swap-design §7.2 P2.3 前置项。

### CLI 配置命令面：ConfigApplication 拆分（2026-10-15）

- `ConfigCommand` 退化为纯参数定义（symbol 声明 + `ConfigCommand.Bind` + `ExecAsync` 转发），全部语义校验、文件读写与呈现逻辑移入 `Apps/Config/ConfigApplication.cs`（sealed partial 实例类，DI 注册 `AddScoped<ConfigApplication>()`），交互向导在 `ConfigApplication.Interactive.cs`。测试改名 `ConfigApplicationTests`（断言未动）。
- 交互式 API key 输入走注入的 `ISecretPrompter`（`Apps/Config/SecretPrompter.cs`，`ConsoleSecretPrompter` 默认实现），`TryResolveApiKey` 不再直接摸 `Console`；非交互回退链：`--api-key` → `--api-key-env` → 可交互时 prompter 补问 → stdin 重定向时报 `API key required` exit 1。
- beta4 陷阱持续有效：`SetHandler(handler, symbol)` 只绑定不注册，option/argument 必须显式 `AddOption`/`AddArgument`（收口在 `ConfigCommand.Bind`）；>8 参数的 handler 走 `InvocationContext` + `GetValueForOption`（`ModelSetAsync`）。
- 验证：CLI 逐命令回归 27/27 PASS；`Environment.SpecialFolder.UserProfile` 不吃 `USERPROFILE` 环境变量（Windows 从注册表 ProfileList 解析），进程级配置隔离只能备份/恢复 `~/.insighta/{config,models,auth}.json`，勿再用假 HOME 方案。

### capture_screen 截图工具与 chat thinking 接线（2026-10-23）

- `capture_screen` 内置工具（V0，`ff9beae`）：截主显示器 → 落盘 PNG（默认 temp，`output` 可指定）→ 默认视觉模型分析 → 文字描述 + footer；`analyze=false` 仅返回路径供 `read_image` 回查。视觉未配置/分析失败**降级为"截图成功+说明"**，不整次报错——截图产物与分析解耦。
- `ScreenCaptureService`（`Vision/`）经 `IShellExecutor` 分平台，服务级 15s 超时，PNG IHDR 手解析尺寸，零图像依赖：Windows PowerShell GDI（**SetProcessDPIAware 必须先于 WinForms 程序集加载，顺序错时 150% 缩放静默丢 44% 像素**，脚本语句顺序由单测锁定）；macOS `screencapture -D 1 -x`（TCC 未授权可能 exit 0 无产物，无法程序化检测"只有壁纸"，错误附授权引导）；Linux 探测链 grim→gnome-screenshot→spectacle→scrot→maim→import（先查 DISPLAY/WAYLAND_DISPLAY 快速失败；探测到≠能跑，逐个回退，全败聚合 stderr）。
- 权限三条线：chat 审批名单（`AgentFactory` ToolPermissionHook）加入 `capture_screen`；run IPC 全工具审批自动覆盖（`IpcPermissionHook` 仅放行 ask_user）；run 默认模式无 hook（与 bash 同待遇）；子 Agent 白名单制天然排除。
- 拍板记录（元培）：命名 `capture_screen`；落盘 vs 内存字节选**落盘**（analyze 因此可拆）；Windows 用外部 PowerShell 编排而非 System.Drawing.Common（零新依赖）。设计文档 `docs/tools/capture-screen-design.md` 已按实现重写（V1 曾评估的"内存字节+一体分析"方案废弃，结论保留在文档调研节）。
- chat thinking 接线（`de4cdb2`）：`ResolveChatThinking` 按 会话 model_overrides → 全局 model_defaults 解析，`run --thinking` / sessions update 落盘的档位在 chat 不再被静默无视；`config get/set primary_thinking`，空串=清除档位回模型默认（复用 `RunCommand.TryParseThinking`）。
- chat `/model` 切换携带 thinking 档位（2026-11-08，TODO #29 收口）：`HandleModelSwitchAsync` 重建 Agent 时补 `ThinkingPreference = ResolveChatThinking(session, config)`（与启动/resume 同链）。决策：非 default 档位必须随切换覆盖——落盘侧切换只改 `Primary.Model` 保留 `Thinking`，重建不消费则档位静默丢失；新模型不支持当前档位时按既有设计显式报错不降级。探针验证：会话切到无能力目录条目的模型 + `thinking=deep` → resume 首轮报 `does not declare support for reasoning preference 'deep'`。同日补 welcome 档位展示：`ShowWelcome` 以 `Model: {model}/{thinking}` 显示合并后生效档位（default 也显式，null → default）。遗留（TODO #29）：chat 非交互 unhandled crash（管道 stdin）；chat 内 thinking 切换入口已于 2026-11-11 完成（见下节）。
- 测试：Agent 412/412（+22：CaptureScreenToolTests 9 + ScreenCaptureServiceTests 13）、CLI 141/141。macOS/Linux 真机验证待做；`insighta chat` 实弹调用一次以验证装配双链（2026-09-20 装配缺口教训）。

### chat `/model` 支持 thinking 档位与 markup 渲染加固（a47504a，2026-11-11）

- **命令形态**：`/model provider/modelId [thinking]`。缺省第三参时沿用 `ResolveChatThinking`（会话 override → 全局 model_defaults）；显式档位则直接用解析值。**落盘只写 `session.ModelOverrides.Primary.Thinking`，不触碰全局配置**——这是会话级切换。
- **切换前预检**：非 null 档位在释放旧 Agent 之前经 `ModelReasoningResolver.Supports()`（能力目录 + `models.json` 的 `reasoning` 部署覆盖）校验，不支持则报 `ChatThinkingUnsupportedFormat` 且**不切换**（不静默降级）。能力目录未收录的模型只接受 default，属既定设计。
- **关键陷阱**：`RunCommand.TryParseThinking("default")` 返回 `(null, true)`——null 语义是「清除 override 回落模型默认」，**不是** `ReasoningPreference.Default` 枚举值。按枚举判断会让 null 落入预检分支并在 `.Value` 抛 `InvalidOperationException`。当前实现用 `requestedThinking is { } preference` 区分。`ReasoningPreference` 枚举里虽有 `Default` 成员，但 null 才是「无档位」的正确表示。
- **`/model` 无参列表**：按 provider 分组（组间无空行）、当前模型整行绿色 + `← current` 标记。着色走 `ChatRenderer.ShowMarkup`，动态部分 `Markup.Escape`。
- **markup 渲染加固（同 commit）**：`ChatRenderer` 的 `ShowError/ShowInfo/ShowWarning/ShowSuccess` 原先把 message 裸拼进 `MarkupLine`——任何含 `]` 的内容（异常消息、用户输入、模型名）都会抛 `Encountered unescaped ']' token`。现四个方法内部统一 `Markup.Escape(message)`，样式标签留在 escape 之外；新增 `ShowMarkup(string)` 作为唯一的有意着色入口（调用方自负转义责任，当前仅当前模型高亮一处使用）；`ShowWelcome` 的 provider/model/thinking/sessionId 一并转义。
- **配套清理**：集中转义后，`SessionsCommand` 里 10 处历史遗留的 `Markup.Escape` 变成双重转义（用户会看到字面 `[[...]]`，其中 session title 是自由文本），已全部移除。**教训：把转义收敛到渲染层属于架构性改动，必须扫一遍存量调用点的防御性转义，否则从「崩溃」变成「显示错误」。**
- 验证：构建 0 警告 0 错误，CLI 测试 144/144。review 由 pi-coder 两轮完成（第一轮抓 resx 与 null/Default 语义，第二轮抓双重转义回归）。

### 桌面工作台进展：模型选择、LAN 与用量环（2026-11-07）

- **P2.5 设置域（模型选择与思考档位）已完成**：CLI 契约 `run --model/--thinking`、`sessions update`、`sessions list --json` 投影先行（Phase A，主仓库），桌面按方案 1 重构选择链路（Phase B，desktop `67ed0b7` 传 `--model-id` 等）。设计经 subagent 评审（3B/9M/6m/3n），交接与实施依据见 `docs/insighta-model-selection-handoff.md`（评审记录在 `insighta-model-selection-review.md`）。
- **LAN observer Phase 0-3 全部完成**（desktop 仓库 `c6181fe` → `2c59e7f`）：Phase 0 接线 Insighta 内核 → Phase 1 observer 完成 → Phase 2 移动端 E2E 验证通过（root cause A closed）→ Phase 3 ask_user 移植 LAN web。LAN 双渲染问题（种子/回放竞态）已根治：用户消息按源 id 判重（`5eaf6e3`），结案归档见 `e85c3f9`；文档在 desktop 仓库 `docs/insighta-lan-observer.md`。
- **用量环（context usage ring）已接线**（desktop `9b5b957`）：数据源为 CLI `agentContextUsageChanged` 事件（见下节），desktop 侧 event-mapper → bridge（`lastContextUsage` 缓存 + `getContextUsage`，resume 继承上一轮最后校准）→ shared session `context_usage` variant → renderer 环。CLI chat 侧不接线（维持现状），desktop 独享。改名同步提交 `0fd1b65`。

### AgentContextUsageChanged 事件：CLI 双来源占用推送（2fd8167 / 2762a0e，2026-11-07）

- `AgentContextUsageChangedEvent`（wire tag `agentContextUsageChanged`，由 `agentContextUsage` 改名而来，`2762a0e`；字段未变）：双来源占用推送——**请求前估算**（消息列表估算值，`AgentLoop.ContextUsageReportDeltaTokens = 50` 增量去抖，`isEstimated: true`）与**响应后校准**（LLM 返回 usage.input+output 真实值，`isEstimated: false`）。
- 字段：`contextTokens` / `isEstimated` / `availableInputTokens`（预算口径 = MaxContextTokens − ReservedForOutput，与 compaction 三级阈值同源）/ `maxContextTokens` / `usageRatio`（0-100）。JSON 里冗余的 `type: "contextUsage"` 属性来自 C# 事件属性，消费方不使用。
- 窗口来源链：`models.json` 的 `context_window` → `ContextBudget.Defaults`（无 glm 条目）→ 默认 128,000；desktop 可经 `--context-window` 显式传入（`config-service.ts` 仅在模型配置了窗口时传）。
- 验证：`insighta run` 实测双态帧（估算 12.11% → 校准 15.32%），desktop typecheck + 32 项目标测试通过。设计文档 `docs/architecture/context-usage-event-design.md`（v2 定稿 `7912842`）。
- 已知边界：`--thinking off` 对 effort 策略模型（如 glm-5.3-flash）直接 run.failed（能力目录只有 default/fast/balance/deep）；桌面侧 thinking 选项需按模型能力置灰。

### 用户消息权威事件与领域 id（2026-11-06）

- 背景与方案拍板：desktop 仓 `docs/insighta-user-message-event.md`（LAN 种子/回放双渲染根因 + 兼容性矩阵）。
- `Message` 领域模型新增 `Id`（12 位，构造即生成，与 `MessageRecord.Id` 同格式）；`MessageConverters` 双向映射（写盘复用领域 id、JSONL 恢复保留原 id，旧记录无 id 时回落 `MessageRecord.Id` 默认值）。**注意：`Message` 是 record，值相等语义现含 id——两份内容相同的 Message 不再相等。**
- `AgentUserPromptEvent` 正名：**进入公开事件流**（此前 Hook-only 注释是旧契约），新增可空 `MessageId`；`RunStreamAsync` 在 `TriggerUserPromptHooks` 之后 yield，事件序 `runStarted → agentUserPrompt → agentTurnStart`；`AgentTurnStartEvent.Input` 保留向后兼容（其他宿主/旧消费方兜底渲染）。
- 实测：事件 `messageId` 与 `messages.jsonl` 落盘 `id` 同值（判重根基）；desktop 按 sourceId 幂等判重，种子/回放双渲染根治（desktop `5eaf6e3`）。
- 测试：全量 807 过（更新 1 个过时断言：`Agent_Should_Emit_Events` 的 `events[0]` 现为 `AgentUserPromptEvent` 且带 MessageId）；glm-5.3-flash 不支持 `--thinking off`（能力未配 off 档，run 直接 failed，属预期行为）。

### Subagent 可观察与 todo 路线定稿（2026-11-09；#35 已按路线 D+ 实施，见「todo 工具落地」节）

基于 `docs/references/percho-subagent-analysis.md` 五方调研（Percho/Pi/pi-subagents/Codex/DSH）定稿两条路线，条目见 `docs/TODO.md` #34 / #35：

- **总原则**：delegate 核心（静态预授权 + 独立子会话 + artifact + 深度 1）已建成，缺可观察性，全是接线（S1，2-3 天）；todo 零起步但协议简单（T1/T2，约 2.5 天）。排期 S1 与 T1 可交错 → T2 → S2。
- **S1**：`CliInsightaSubagentAdapter` 委派结果填 `ToolResult.Metadata`（agent/model/tokens/childSessionId/artifactsDir）→ desktop event-mapper 按 `extractSubagentRuns` 结构检测点亮 SubagentRunCard；子会话只读检视以 childSessionId 走现成 session replay（替代上游 sessionFile 裸路径）。
- **S2**：per-agent deny patterns（`SubagentDefinition` 声明字段 → 子 Agent `DenyRules`）+ 权限拒绝原因枚举化（超时/断连/宿主崩溃三态 fail-closed）。
- **todo 设计定案（已被推翻，留档）**：此节为 2026-11-09 旧案"工具结果即态"（todo 进消息流）。2026-11-11 设计评审 v2.6 拍板路线 D+（todos.json 状态文件 + Layer 4 注入），以实现为准，见「todo 工具落地与实弹验收」节；推翻理由与五路线对比见 `docs/architecture/todo-tool-design-review.md` §3。
- **不做清单**：message-board 协作、完整 activation 树、FleetView 编排面板、background 委派变体（`run --profile` 协议在，按需启用）、OS 沙箱（远期）。五方对比反证强制深度 1 正确（DSH 亦需 maxDepth 限深）。

### delegate_batch 并行委托（2026-11-09，d57b0db 已合入）

- `BatchDelegateTool`：1-10 路原子委托一次调用，每路独立子会话与结果，单路失败（如上游限流）不传染成功路，失败路单独 `delegate` 补跑即可；`DelegationToolNames` 是委派族工具名单一事实来源（防子代理深度逃逸）。
- 实测：3 路并行启动间隔 ~6ms、总耗时 ≈ 最慢单任务（2.9× 收益）。限流结论修正：上游是滚动速率窗口而非固定并发上限（4 并发曾挂 3，同日混合编组 4 并发全过）。

### pi 外部子代理——派发形态（2026-11-09，merge ec16181 已合入）

- **动机与范围拍板（元培）**：指挥 codex / claude code 缺正经 CLI 协议，Pi（piagent.fyi）的 `--mode json` 提供文档化宿主契约，以它练手；**pi 侧只做派发任务，RPC 长驻多回合 / steer / followUp 明确不做**。
- 单一 `delegate` 入口按 AdapterKey 路由（契约当初已预留）：`PiSubagentDefinition` + `CliPiSubagentAdapter`（spawn `pi --mode json`，事件流消费至 `agent_settled`），`SubagentDispatcher` 零改动。pi-coder 定义在 `~/.insighta/subagents/pi-coder/`，模型走智谱 Anthropic 兼容端点（与主代理同池），pi 配置 `~/.pi/agent/models.json`（`api: anthropic-messages`）。
- storage 路径接口：`IMessageStorage.GetSessionDirectory(sessionId)` 默认 null / `JsonlMessageStorage` 实现——两个 adapter 的会话路径全部从 storage 派生，磁盘布局成为 storage 私有细节。
- `SubagentInvocationResult.SessionId`（裸 UUID，按文件名 `Guid.TryParse` 解析）与 `SessionReference`（可打开绝对路径）分离；脚注 `[subagent session: <path>]` 供主 Agent 回查 pi 原始历史。pi 会话按委托持久化在 `{父会话目录}/pi-sessions/{invocationId}/`（2026-11-18 由 `pi` 改名，与无父会话时的全局兜底根 `~/.insighta/pi-sessions` 统一）。
- 安全决策（已记录）：pi 会话 JSONL 绕过 `ToolResultProcessor` 脱敏管道（原样落盘）；`invocationId` / `parentSessionId` 路径白名单拒绝 Windows 保留设备名。pi 交叉 review 判定跨平台无 blocker。
- 混合编组实弹（2 Insighta + 2 pi 一次 delegate_batch 全过）：两套引擎独立统计仓库 .cs 文件数交叉吻合、pi 的 git log 看到主仓库合并提交（工作目录继承宿主）、两个 pi 进程启动差 7ms。
- **教训：** 消费 pi 事件流必须读到自然结束，管道早闭（如 `Select-Object -First 1` 掐死 stdout）会导致 pi 会话不落盘。

### todo 工具落地与实弹验收（2026-11-12，路线 D+）

- **T1 完成（bf43d1a + review 修复 1a7346f / 050d098）**：`todo_write` 整表替换工具 + `SessionTodoStore`（todos.json 原子写、损坏回落"从未写过"）+ Layer 4E 注入（`TodoContextFormatter`，≤20 全列）+ `AgentTodosChangedEvent`（落盘成功后才发，ToolCallId 锚点）+ Turn 内快照冻结（prefix cache 前提）；v2.10 增补：tool result 回显清单全文（弥补注入快照 Turn 内滞后）+ `BatchDelegateTool` SemaphoreSlim(4) 并发闸门。注册与注入联动：工具未注册不读快照；子代理 Profile 排除工具即关闭注入。
- **T2 完成（desktop `616d6a6`）**：todos.json 直读恢复 + agentTodosChanged 实时映射 + 显式空面板态；LAN projector/server 数据路径已通。CLI 不加面板（回显统计行即足）。
- **验收（详见 TODO.md #35 验收节）**：集成 `AgentTodoRoundTripTests` 3 项（含**外部直写 todos.json→首轮可见**回归）；实弹 IPC run 全链路（审批→落盘→事件→allowAlways→resume 零审批）；无历史会话外部写入判决测试（标记条目仅存在于 todos.json，模型准确报告——注入端到端实证）；D+ 专项——探针实证 Turn 内两次 prompt 构建字节一致（52832），两轮 turn `cacheHitTokens=25152/50461`（≈50%），跨进程 resume cache 零命中（glm-5.3-flash 缓存不跨进程，D+ 收益只在 Turn 内兑现）。Agent.Tests 478/478。
- **实弹三发现**：① 默认 run 模式排除 todo 是 1a7346f 有意决策（非交互安全默认），实时事件仅 IPC 模式可用；② 双通道竞争——回显（历史）与注入快照不一致时 glm-5.3-flash 锚定历史（探针实证 prompt 已含新清单），非缺陷，todos.json 才是权威；③ BOM 加固候选——UTF-8 BOM 会让 SessionTodoStore 静默回落"从未写过"（SessionToolPermissionStore 同族），建议读取前跳过 BOM。
- **遗留**：desktop"从未写过"占位符态与 LAN 卡片视觉复核。chat 交互式实调已于 2026-11-12 完成（元培人工执行：审批弹出 + 回显 + 落盘 + allowAlways 全过，测试会话已按 CLI 清理）。

### 千问模型推理能力条目（2026-11-13，方案 A 落地）

- 起因：元培给出千问平台 thinking 文档，要求更新相关模型的推理强度映射。核对发现**文档协议与实际接线不一致**——文档讲的是 OpenAI 兼容协议，而本机 `qwen` provider 是 `adapter=anthropic`（`token-plan.maas.qianwenaiapi.com/apps/anthropic`）。能力目录按 `(adapter, model_id)` 建键，所以条目必须落 anthropic，OpenAI 那套 `enable_thinking` / 顶层 `reasoning_effort` 不适用。
- 平台事实（Anthropic Messages）：强度旋钮是 `output_config.effort`，`thinking.budget_tokens` 已标注**即将废弃**；`qwen4-max-preview` / `qwen3.8-max` / `qwen3.8-flash` 默认 `xhigh`，可选 `xhigh`/`medium`/`low`，`max`/`high` 映射为 `xhigh`；三者均混合思考模式、默认开启，可 `thinking:{type:"disabled"}` 关闭。
- 卡点：`AnthropicAdapter` 的 Effort 分支发 `thinking:{type:"enabled"}` + **顶层 `reasoning_effort`**（当初为智谱 GLM-5.3 端点实测验证的形状），仓库内无 `output_config` 支持 → 只加 effort 映射等于假映射。故拆成 A（纯数据）/ B（改适配器），元培拍板先 A、B 记备忘。
- A 已落地：能力目录新增三条 `anthropic/qwen*`，`strategy: none` + `supported: [default, off]` + `off → thinkingDisabled`。`off` 可用，`fast/balance/deep` 仍显式报错不静默降级。`glm-5.3` / `glm-5.3-flash` 现有 `low/high/max` 且无 off 的映射与文档一致，未改动。
- B 见 `docs/TODO.md` #39（wire 形状区分方式、映射建议 `fast→low / balance→medium / deep→xhigh`、`minimal` 在 Anthropic 侧不可用、可选前置探针）。
- **教训**：目录按 `(adapter, model_id)` 建键这步是对的，真正的雷区是适配器把 wire 形状硬编码成单一供应商形状。新增模型条目前必须先核对该 provider 实际使用的 adapter 与对应协议文档，不能拿同名模型的另一种协议文档直接套。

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
- **核心机制**：模型停止（无 tool call）→ `StopDecisionPipeline` 评估策略 → `TodoStopPolicy` 查 todos.json 有 pending/in_progress → 以 user role + `<system-reminder>` 注入轻推（`Source=SystemInjection`，存储保留、LLM 投影丢弃）。Step 1 仅 Soft 档：轻推 1 次后模型再停即放行（`NudgedThenStopped`）。
- **装配判据 = 权限策略代理指标（元培拍板）**：`ShouldAssembleStopCheck(enableStopCheck, permissionPolicy, agentConfigOverride, sessionId)` 纯函数——`Default` 必然存在审批应答方（chat 终端 / run IPC 宿主，"Default 且无宿主启动即快速失败"保证）= 有人；`FullAccess` = 无人值守不装配（Step 2 Hard 档再面向）；子代理经 `template with` **克隆父的 Default 策略**，靠 `AgentConfigOverride is null` 排除。`chat --permission-policy full_access` 有意不装配（跳过审批 = 模型自由发挥语义）。
- **Source 语义（§4.6 补强小节）**：null 即用户——`MessageSource.User` 是无赋值点的显式占位；写投影 `_ => null` + `WhenWritingNull` 保证常规消息与存量 jsonl 逐字节一致；读投影精确匹配 `"system_injection"`。禁止事项：不得给 User 赋值 / 不得写 `"user"` 字符串（读写投影不对称 → 往返不守恒 + desktop「非 null 即系统消息」误渲染 + 存量新老分裂）。消费方三分法：null → 用户气泡；`system_injection` → 灰 system note；其他值按各自来源渲染。
- **收束原因五值**：Natural / NudgedThenStopped / MaxRounds / MaxRoundsWithUnfinishedWork / StopHookGaveUp（Step 2）。`AgentResult.Reason` + `UnfinishedWorkSummary` 落 run JSONL（camelCase，additive 对 desktop 安全）。最后一轮停止与空文本止损出口均读管线状态（越界放行走 `ReasonHintForAllow()`，防轻推被抹平为 Natural）。
- **pi 两轮 review 教训**：
  - **Major#1 判据内联测不出错**：守卫"无 SessionId 不装配"对 chat 对、对 run 全错（run 恒建会话），实弹只有 chat 暴露不了。抽纯函数 + 8 行矩阵测试（Cli.Tests/StopCheckAssemblyMatrixTests）是判据类逻辑的最低配置；
  - **Major#2 越界防御抹平轻推**：`round < MaxToolRounds` 守卫让"轻推后最后一轮停"的 NudgedThenStopped 丢失为 Natural——防御路径也要感知状态；
  - Major#3 CLI 分流缺失：resume 回放注入显示成用户气泡 → ChatRenderer 灰 `◇` 行 + 剥标签 + `Markup.Escape`；
  - Minor：OCE 必须在 fail-open catch 前 rethrow（取消是宿主中止信号不是策略异常）；`ITodoStore` 走 `sp.GetRequiredService` 不绕容器；
  - **BOM 修复误报（最重要）**：pi 一轮 Minor#8 称"todos.json 带 BOM 静默回落"——实际 #48 的 `ReadAllBytesSafe` 早在 2026-11-25 就剥离 BOM，pi 没追调用链，我没查既有落地就"修复"了不存在的问题（不可达死代码 + 虚构 Bug 场景注释），二轮复审也没抓到，直到收尾查 TODO.md 时才对出冲突。**教训：接受外部 review 发现前必须核实调用链与既有实现；review 结论里"某行为缺失"要区分"没实现"和"在更底层实现了"**。
- **实弹验证**：三场景闭环（8017191d5c7c）——停 → 注入（jsonl source=system_injection）→ 轻推继续 → NudgedThenStopped 放行日志；全清零注入；纯聊天零干预。验证脚本 `tools/verify-stop-decision.py`（注意：CLI 日志按进程分文件 `YYYYMMDD_NNN.log`，脚本曾按单文件匹配漏检；日志行带 `[sessionId]` 前缀可过滤）。assembled 每 turn 一行（每轮重建管线的实现使然）。
- **开关**：config `enable_stop_check`（默认 false）+ `INSIGHTA_STOP_CHECK=1` 环境变量覆盖。
- **遗留**：Step 2 Hard 档（裸 run/FullAccess + MaxStopHookBlocks + StopHookGaveUp）；desktop 消费 `Result.Reason`（"继续跑？"弹窗依据已就绪，文案勿据滞后 summary 声称 pending）；TODO #49 chat ask_user 卡住（Live/SelectionPrompt 时序嫌疑，与 2026-08-21 串行边界"未完成实机回归"同族）；max-rounds 收尾 prompt 迁移统一管线（Step 1 切割项）。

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

## 当前问题与改进方向

### run 通道 × 策略收束（Step 3，f034d1f，2026-11-13）

- `RunPermissionMode` 枚举删除无替代：通道是入口固有属性（chat=Terminal / run=Stdio）不可选；策略（Default/FullAccess）驱动审批；工具可用性归 profile/capability——三轴正交。
- run 恒全量 host 池，ask_user 按策略二选一（Default 真 IPC ask / FullAccess no-op）；过渡态裁剪名单 `NonInteractiveDeniedTools`（16 个）整体删除，"安全只读批处理"由现有 explorer/researcher 模板表达（选项 A 拍板，不新增 reader 模板）。
- Default 且无宿主（stdin 未重定向）启动即快速失败；stdin-task 允许性按策略换键（FullAccess 保留管道传 task，显式 UTF-8 解码保留）。
- profile 隐含 FullAccess，仅与显式 `--permission-policy default` 互斥；permissions.json AllowAlways 跨档位继承（SecurityPolicyHook deny 仍每次评估）。
- 策略解析链两级 `--permission-policy > Default`，刻意不入 config.json（full_access 风险自担语义要求每次显式决策）。
- 决策细节 D1-D8 见 `docs/architecture/run-channel-policy-convergence-design.md`；desktop 侧已接线 `--permission-policy`（2026-11-16 确认）。

### Subagent 正向投影与 adapter 单例化（①②，55ca548 / 2e43b62，2026-11-13/16）

- ① 正向投影：`CliAgentRuntime.CreateSubagentToolPool(definitionId, toolNames, hostPool, allowedToolNames)` = `toolNames ∩ hostPool − DelegationToolNames.All`，adapter 与 run profile 投影共用。委派族在子 registry 结构性消失，深度限 1 由结构保证而非黑名单；`ExcludedToolNames` 委派族条目随之删除；null toolNames 按空白名单防御。
- ② adapter 单例化：core 增不透明标记 `ISubagentHostTemplate`，`SubagentInvocationContext.HostTemplate` 携带 per-assembly 模板；CLI `CliHostTemplate(AgentCreationOptions)` 类型化解包。`CliInsightaSubagentAdapter` 只持应用级服务（runtime 级 `??=` 缓存），无状态、delegate_batch 并行安全；真应用单例仅被 IAgentFactory Scoped 生命周期阻塞，可无损升级。
- 实例隔离决策不变：`CreateHostToolPool()` 每次返回独立实例（含 FileReadState），父子不共享可变工具状态。

### Subagent 审批透传（③，da31aec，2026-11-16）

第三阶段最后一块。`SubagentApprovalPolicy`（Silent/Passthrough，core Subagents 包）让子代理工具审批与 ask_user 经父代理交互通道透传，用户最终决策；Silent 默认零变化。设计与 D1-D7 拍板记录见 `docs/architecture/subagent-approval-policy-design.md`。

- **D2 config 继承**：`CliConfig.subagent_approval`（silent/passthrough，JsonStringEnumConverter camelCase），无 run flag、无 RunRequest 字段——子代理治理是 Insighta 内部控制策略，非宿主任务级授权。与 PermissionPolicy 不同待遇的原则：后者入 config 可能静默放宽安全姿态（宿主忘传→full-access），前者基线是 Silent（静态预授权），config 只能从基线收紧，无静默放宽方向。
- **通道与注入**：`ISubagentInteractionChannel`（CLI 层）+ `StdioSubagentChannel` 包装父 run 的 `IpcPermissionHook`/`IpcAskChannel` 共享实例——pending 按 id 键控、writer 有写锁，stdin 路由与 CancelAll 零改动天然覆盖子请求。通道实体搭 `CliHostTemplate(Template, Channel)` 可选位，core 契约不动。`SubagentPassthroughHook` 由 adapter 创建后 AddHook 注入（AgentFactory 零改动）；`EnableInteractiveToolPermission` 保持 false 不翻转。
- **协议**：`permission.request`/`ask.request` 增可选 `source`（`subagent:<definitionId>`）+ `invocationId`（区分同 definition 并行实例），主代理帧字节级不变；应答帧不变（Guid id 路由）。`IpcAskChannel` 用重载而非可选参——方法组绑定 `AskUserTool(ipcAsk.AskAsync)` 不考虑可选参数。
- **D5=b chat 留后续**：子代理审批是嵌套冲突（发生在 delegate 工具调用内部，进度 Live 正合法活跃），串行边界只解决顺序冲突、管不到"工具内部"；chat 完整支持需 Live 暂停 + 全局提示锁，且既有串行+Live 组合本身未完成实机回归，风险复利。v1 chat 不建终端通道，走降级。
- **降级与安全**：Passthrough 无通道 → Silent + stderr Warning（run FullAccess / chat / profile run）；相对用户期望是放宽，但 Silent 是静态预授权基线，非权限放大。SecurityPolicyHook 无条件、deny 不可绕过；pi adapter 恒 Silent（外部引擎无钩子注入面）。
- **D6 AllowAlways**：自然落子会话 permissions.json（复用 factory seeding/持久化，同会话同授权身份）；**D7**：run.started 不加 subagentApproval 字段（config 继承后漏传陷阱消失）。
- **sequence 竞态修复**（desktop E2E 中 explorer 子代理发现，同 commit 修复）：帧序号分配从 CreateEnvelope（锁外 Interlocked.Increment）移入 WriteAsync 写锁（`++_sequence`），分配与落盘同临界区，并发发射流程序号单调无空洞；CreateEnvelope 留占位保 wire 字段序。RunJsonlWriterTests 2 项锁定（64 路并发）。
- **ask_user 双形态**：descriptor 声明的 ask_user 在 Passthrough 激活时经父通道透传，否则 no-op；未声明者不获得询问能力（白名单语义不变）。
- 验证：14 项新测试，Cli 207 / Subagents 82 / Orchestrator 51 / Agent 479 全绿；三轮实弹见最近验证。后续：run 级自动化集成测试、chat 侧透传、config 命令面（元培手动）。desktop source 身份展示已完成（desktop `feat/permission-source-display` 5fb19cf，2026-11-23 更新至此）。

### Subagent 实时状态通道 + Details 落盘（#34 S1-P2，d60002a，2026-11-16）

- **通道选择**：不加专用事件，走 `ToolProgressUpdate.Details`(object?) + 现有 `AgentToolProgressEvent`。core 不感知 subagent 领域，通用载荷槽；未来其它工具结构化 progress 天然复用。
- **契约**：`SubagentRunDetail` +Status(required, queued/running/done/failed/aborted)/Index(optional, 1-based)；`SubagentRunStatus` 五态常量；全字段显式 `[JsonPropertyName]` camelCase（存储通道无 naming policy）；`TokenUsage` 显式命名保证双通道同形。
- **batch 发射器**：`BatchProgressEmitter` 持有请求序槽位数组（初始全 queued），lock 保证「状态更新+发射」原子有序；闸门获取→running；异常路 MarkFailed；取消路径 MarkAborted best-effort（CancellationToken.None）。`SlotReporter` 合并单槽→全量定序快照，纯文本加 [agentId] 前缀，结构化快照不加前缀。
- **单路桥接**：`ParentToolProgressReporter` 事实变化驱动（SessionFile/ChildSessionId/Status 迁移才发快照，round/tool 中间 Status 纯文本透传防洪泛）。adapter 双路（Insighta/pi）Started 携 session 事实 + 终态快照。
- **Details 落盘**：`Message.Details` [JsonIgnore]（纵深防御，naive 序列化不泄漏）→ `MessageRecord.Details` 顶层（WhenWritingNull，与 ToolResultState 同族）→ messages.jsonl。AgentLoop 从 `result.Result.Details` 填入；`ToLlmMessage` 读回 Message.Details 不进 Content。压缩 with/原引用自然保留，消息丢弃/替代时随之销毁。**冒烟修复**：落盘位置从 ToolResultContent 块内（tool 消息 Content 是 TextBlock[]，该分支永不触发）改为 MessageRecord 顶层。
- **脱敏**：`ToolCallProgressReporter.RedactDetails` 序列化→redactor→JsonElement；带 JsonStringEnumConverter(CamelCase) 保证 subagentType 输出字符串非整数。
- **LLM 隔离三道保证**：Details 不在 Content 里；适配器只序列化 Role+Content；[JsonIgnore] 兜底。压缩策略无需适配（MicroCompact with 保留、SessionMemory/Traditional 原引用保留）。
- **desktop 消费链路**：mapper 按 details 存在性过滤不判工具名；reducer start 判 delegate/delegate_batch 建槽设 placement；update 靠 placement 门控逐槽替换。纯文本 progress（bash 等）本次维持丢弃，流式展示为独立后续项（TODO #19）。
- 验证：隔离测试更新为新契约 + 9 项新增；全量 777 绿（Agent 488 / Subagents 82 / Cli 207）；实弹 delegate_batch 双路成功 + 失败路覆盖（`smoke-review.jsonl` 保留）。desktop §5 已具备接入条件，无阻塞。
- 设计文档：`agent-invocation-design.md`「实时状态通道与 Details 持久化」节；desktop handoff `subagent-live-status-handoff.md` §3 为线上契约唯一事实源。

### 工具面收束：放行档接线 + write_todo 改名 + delegate 合并（2026-11-19）

- **放行档接线**：`AgentOwnToolNames` = whereami / search_memory / write_todo，`IpcPermissionHook.RequestAsync` 与 `SubagentPassthroughHook` 显式消费常量集豁免审批（此前仅 chat 敏感名单天然合规，run IPC 全量 gate 与 cli-runtime-foundation-design §2.1 不符）。search_memory 经评估入档（只读自省，定义放宽为"自身状态 + 只读自省"）；**ask_user 不入档**——协议冗余豁免（自身即 ask.request 通道）与无副作用豁免语义不同，且其可用性随策略变化与"MUST NOT trim"契约冲突；名字收敛为 `AskUserTool.ToolName` 常量，两 hook guard 保持独立。档位契约 = "在场则不得裁剪/不得审批"，**不是无条件进基础池**（search_memory 按记忆能力条件注册，CliAgentRuntimeTests 据此修正）。
- **todo_write → write_todo**：与 write_file/read_file/edit_file 的 verb_object 惯例对齐；`TodoToolNames.Write` 常量值 + 三个 prompt 资产（core-instructions / todo-context / todo-context-summary）+ 全部消费点同批更新。desktop 实时链路（agentTodosChanged + todos.json 直读）与工具名无关，零改动。
- **delegate 合并**：旧单条 `DelegateTool` 删除，`BatchDelegateTool` 改名 `DelegateTool`（工具名 `delegate`，`delegations` 数组 1..10，schema 补 minItems/maxItems）。契约（`IAgentDelegationHandler` + `AgentDelegationRequest{AgentId,Task,ParentContext}`）迁至 `Tools/AgentDelegation.cs`；`DelegationToolNames.All = [delegate]`，深度 1 结构性排除自动收敛。**单条透传**：`DelegationOutcome.RawResult` 保留子代理原始 ToolResult，count==1 直接返回（文本/artifact/IsError 与旧单条字节级一致，无批式标签）；执行统一走批机制——单条也过共享并发闸门（修复旧漏洞：主代理并行发多个单条 delegate 曾绕过 4 并发上限）。单条 progress 快照带 index=1 + queued→running（旧单条 fact-driven 无 index）。
- **desktop（另库，先落兼容）**：reducer start 占位改**数组优先**（`delegations` → N 槽；扁平 `{agent_id,task}` 仅旧单条回放兜底），`isInsightaDelegateToolName` 保留双名识别历史。progress/end 路径本就按 details 形状消费不判名（元培确认 §5 已接线）；start 占位是唯一判名点，合并前必须修。新增 3 项合并契约测试，相关 55 项 + shared/backend typecheck 绿。
- **验证**：Agent 496 / Cli 221 / Subagents 92 全绿；实弹双场景 PASS（`D:\temp\verify-tool-surface.py`）——whitelist 三工具执行零审批帧；delegate 单条 detailsRuns=1 / 双条 detailsRuns=2，11 帧 index 快照 queued→done，passthrough 配置下子代理审批 source 标记正确。
- **教训**：① 契约迁移必须 `git show` 对照原文，凭摘要记忆写 record 形状导致编译失败（AgentDelegationRequest 实为 required init 属性 + ParentContext，进度经 context 传递而非独立参数）；② run JSONL 的 agent 事件包裹在 `type=agent.event` 信封的 `event` 字段，progress 载荷字段名是 `progress` 不是 `update`——验证脚本两处踩坑；③ 测试迁移后首轮 8 失败根因是执行 helper 仍调旧工具名（注册表已无 delegate_batch），类名/常量改完还要扫调用字面量。

### delegate 缺省克隆：ad-hoc 子代理（2026-11-19，元培验收通过）

- **语义**：`delegations[].agent_id` 改可选——省略 = 基于主代理模板克隆临时子代理（`dynamic-subagent-designs.md` 档 1 最简形态：base 就是主代理自己）；**id 拼错是硬错误**（错误列 `Available: ...` 清单供模型自纠），绝不静默 fallback 到克隆；非 CLI 宿主模板显式报 "Ad-hoc cloning requires a CLI host template"。
- **ad-hoc 定义**（`CliSubagentDelegationHandler.BuildAdHocDefinition`）：内部 id `adhoc-{8位}`（session 布局 + passthrough 审批 source 标记有意义）、**ToolNames 显式全池**（正向投影对 null 防御成空白名单，不能省）、Model null → 跟随 primary、`IncludeProjectInstructions` 默认 true（带 AGENTS.md，即"克隆主代理"）、MaxToolRounds 子代理默认 15；**不写 catalog**。
- **显示名与内部 id 分离**：`SubagentRunDetail.Agent` → `string?`（序列化 WhenWritingNull 省略字段）→ desktop 卡片回落 **Worker N** 占位（既有防御逻辑，desktop 零改动）；CLI progress 的 SlotReporter 对无名槽不加 `[agentId]` 前缀；多路聚合标签显示 `[adhoc]`。内部 id 不进显示层。
- **能力面提示**：克隆体 = 全宿主工具池 − 委派族（比任何具名白名单子代理都宽），Silent 配置下直接放行——这是显式决策非缺陷；工具描述引导"具名定义通常更精简对口，匹配时优先用，缺省克隆留给没有合适具名定义的场景"。
- 验证：Subagents 96（+4）/ Agent 496 / Cli 221 全绿；实弹验收通过（元培确认 desktop Worker N 显示效果）。

### 当前待办

1. **AgentFactory 通道无关化收尾（refactor/agentfactory-kernel）** — 代码与测试全绿（1152）+ chat 实弹验收通过（含 /model 补验 `ChatApprovalHookAttachmentTests` 2/2），剩双 commit 提交（①③④⑤ 一个、②串行 clamp 独立一个，等元培指令）。`IsInteractiveSession` 长期移除方向记 TODO.md #50。
2. **Subagent 权限补齐（#34 S2）** — per-agent deny patterns、拒绝原因枚举化、`insighta subagents` 命令面查漏。审批透传 v1 已落地（#41），chat 侧透传与 run 级集成测试是其后续。
2. **审批透传后续（#41）** — run 级自动化集成测试（RunProtocolTests 锁实弹路径）；chat 侧 Passthrough（先补既有串行+Live 实机回归，再 Live 暂停 + 提示锁 + TerminalSubagentChannel）；config 命令面（元培手动）。desktop source 身份展示已完成（见「Subagent 审批透传」节）。
3. **desktop §5 接线（另库）——已完成**（元培 2026-11-19 确认基于 details 消费）；start 占位判名点已随 delegate 合并改为数组优先（见「工具面收束」节）。剩余：回放旧会话的 delegate_batch 帧已有兜底，无需额外工作。
4. **CLI 命令面与健壮性** — #40 根 --help 子命令清单；#38 sessions delete 文件锁友好提示；#29 遗留 chat 管道 stdin crash；#35 遗留 BOM 读取加固（待拍板）。
5. **Memory 自动注入校准** — 用本地候选筛选日志和真实会话调整初始覆盖门槛。
6. **Hook 事件契约** — 细化取消/中止场景（`DoneReason.Aborted`、`OperationCanceledException`）。
7. **Telemetry** — Agent Dashboard 补 Turn 指标、Jaeger Trace Drilldown；低基数行为指标（工具链长度、AskUser 频率、compaction）确认语义后新增。
8. **运行时用量** — 区分流式模型未返回 token usage 与真实的 0。
9. **L3 Orchestrator** — 继续开发编排能力。
10. **WasTruncated 消费者** — `AgentResult.WasTruncated` 已生产未消费（`docs/TODO.md` #24）：候选 EventRenderer 截断提示、telemetry 指标。

Agent 服务生命周期已明确：当前 Agent 私有 Provider 只支持 Singleton 和 Transient，不支持 Scoped；约定见 `docs/architecture/agent-service-lifetime.md`。

## 最近验证

- 2026-11-27：AgentFactory 通道无关化（refactor/agentfactory-kernel）——构建绿 + 全量 1152 全绿（Agent 595 / Cli 268 / Subagents 96 / LLM 142 / Orchestrator 51，新增判据矩阵与豁免一致性测试）+ lint verify 过（-Include 全部改动文件）。chat 实弹待元培人工验收（审批 / ask_user / /model 后 hook 存续）。详见「AgentFactory 通道无关化」节。

- 2026-11-25（晚）：bash guard 第二轮实弹（会话内直接执行，10 例全拦截零穿透）。判别命令确认会话即新 CLI；guard 层 3 例 / deny_list 1 例 / 模型层 6 例；format 双条件语义实弹确认（`Get-Date -Format o` 放行、`format X:` 拦截）；夹具完整性事后校验无损。全量测试 Agent.Tests 559 / Cli.Tests 241 绿。详见 security-design.md §10 第二轮记录。

- 2026-11-25：BashTool 危险命令过滤声明式重写 + reviewer 加固轮收口。reviewer 抓出 H1 链式命令结构性绕过（`echo hi && rm -rf /` 穿过全表）等 6 项，全部修复；`anyToken` 参数解决 Get-Help 自省误伤。BashTool 70/70、Agent.Tests 559/559 全绿；deny_list `dd if=*`→`dd of=*` 修正。驱动脚本与证据保留在 `D:\test\guard-fixture\`。

- 2026-11-19：工具面收束三件套（放行档接线 / write_todo 改名 / delegate 合并）全链路验证。三套测试全绿（Agent 496 / Cli 221 / Subagents 92）；实弹双场景 PASS：run IPC 下 whereami+search_memory+write_todo 顺序执行零 permission.request；delegate 单条（detailsRuns=1，原始结果透传）+ 双条（detailsRuns=2）经共享闸门与定序 emitter，11 帧 index 快照 queued→running→done，passthrough 配置下子代理 glob 审批带 source=subagent:explorer 标记、父 delegate 审批无标记。desktop 侧 reducer 数组优先改造 + 3 项新契约测试，相关 55 项 + typecheck 绿；desktop 真机回归通过（元培 2026-11-19 确认）。驱动脚本 `D:\temp\verify-tool-surface.py`（帧解包：agent.event 信封 event 字段 / progress 载荷名）。

- 2026-11-16：Subagent 实时状态通道 + Details 落盘（#34 S1-P2，d60002a）。实弹 delegate_batch 双路（explorer×2）：progress 快照全量定序（queued→running→session 回填→done/failed），end details 含 status/usage/childSessionId/artifactsDir，messages.jsonl 顶层 details 落盘，其它工具 hasDetails=False（WhenWritingNull）。失败路（安全策略拒绝）携带终态明细。冒烟修复两处：Details 落盘位置（ToolResultContent 块内→MessageRecord 顶层）、RedactDetails enum 序列化（整数→字符串）。隔离测试更新为新契约 + 9 项新增；全量 777 绿（Agent 488 / Subagents 82 / Cli 207）。`smoke-review.jsonl` 保留供 desktop 对照。desktop §5 已具备接入条件。

- 2026-11-16：子代理审批透传（③，da31aec）三轮实弹全过。CLI run IPC（workbuddy/auto）：父 delegate → explorer 子 glob，标记帧 source=subagent:explorer + invocationId 正确、父帧无标记、应答路由命中、run.completed（驱动 `tools/verify-subagent-passthrough.py`）。desktop 单子代理：glob 审批弹窗正常弹出，AllowAlways 落子会话 permissions.json，会话链接 parent_invocation_id=父 delegate 调用 id。desktop delegate_batch 并行（reviewer 计数 + explorer sequence review）：两子会话 created_at 差 33.6μs，三份 permissions.json（父/reviewer/explorer）互不污染，explorer 二次 read_file 0s 短路（首次 2s 等审批），交错审批按 id 路由零串扰；explorer 发现 _sequence 锁外分配真实竞态，同 commit 修复（移入写锁）+ 64 路并发回归。14 项新测试；Cli 207 / Subagents 82 / Orchestrator 51 / Agent 479 全绿。同日补记 Step 3 收束（f034d1f）与 ①②（55ca548 / 2e43b62）架构记录；超时测试稳定化（c50fc34）与 #40 条目（d3d24b2）单独提交。

- 2026-11-13：千问 qwen 系列推理能力条目（方案 A，纯数据）。已验：JSON 只读校验通过（15 条，三条 `anthropic/qwen*` 形状正确）、CLI 项目构建 0 警告 0 错误、asset 已复制到 `bin`、逐条比对 `ModelReasoningResolver.Validate` 规则均满足（`strategy: none` 只映射 off，anthropic 仅接受 `thinkingDisabled`）。**未验**：全量测试（`Cli.Tests` 被并行 AgentFactory 重构遗留的 `CliAgentRuntimeTests.cs:24` CS7036 阻塞，与本次改动无关；`LLM.Tests` 按元培指示中止）、`--thinking off` 端到端实弹。元培实机反馈千问模型运行正常。B（`output_config.effort` 适配器形状）记为 `docs/TODO.md` #39 备忘。

- 2026-11-12：markup 加固回归补修——扫描发现 `HandleCompactCommandAsync` 4 处 compaction 资源串调用点仍走 Show 家族（ChatCompacting/Compacted/NothingToCompact/CompactFailed），标签被 Escape 成字面文本（a47504a"扫存量调用点"漏网，compaction 少见故未实测到）。已改走 `ShowMarkup`；`ChatCompactFailedFormat` 的 `ex.Message` 插值按 ChatAskUserPrompt 金标准先 `Markup.Escape` 再插值。扫描工具固化为 `tools/scan-tagged-resx.py`（resx 带标签资源 × 全量调用点比对，8 个带标签资源全过）。Cli.Tests 167/167、Agent.Tests 478/478。

- 2026-11-11：chat `/model` thinking 档位接线与 markup 渲染加固（`a47504a`）。实机测试暴露三个 bug 并全部修复：Spectre 把 `[thinking]` 当样式标签解析（资源文案改字面写法）、`ChatCurrentModelMarker` 资源乱码（英文 resx 曾被 PowerShell 编码链破坏，git 恢复后用 Python 显式 UTF-8 重建）、`/model <model> default` 的 nullable `.Value` 崩溃（`TryParseThinking` 对 default 返回 null 而非枚举 Default）。同批修复 `ChatRenderer` 全家族零转义导致的 markup tokenizer 崩溃（`ShowError(ex.Message)` 遇含 `]` 的消息必炸），并清掉 `SessionsCommand` 10 处双重转义。构建 0 警告 0 错误，CLI 测试 144/144；pi-coder 两轮 review。教训：编辑含中文的 resx 一律用 .NET/Python 显式 UTF-8 API，禁用 PowerShell `Get-Content`/`Set-Content`。

- 2026-11-09：delegate_batch 与 pi 外部子代理双实验收官并合入 `research/desktop-ui`。delegate_batch 两轮测试（3 路 6ms 并行 / 限流部分失败隔离）；pi 派发实弹（json 事件流、会话落盘、SessionReference 回查，文件名 UUID == pi header id）；pi 交叉 review 跨平台无 blocker；混合编组（2 Insighta + 2 pi）4 路全过、.cs 文件计数交叉吻合。Subagents.Tests 69/69、Cli.Tests 144/144、Agent.Tests 446/446。
- 2026-08-04：MemoryManager 与 SqliteMemoryProvider 定向测试 42 项通过，覆盖自动快照筛选、访问计数和 SQLite FTS 行为。
- 2026-08-11：协议感知多行输入在 Windows Terminal 与 Warp 实机验证通过，包括 Shift/Ctrl+Enter、bracketed paste、Win32 Input Mode 与控制序列清理。
- 2026-08-12：CLI 对话时间线、挂起缩进、交互选项对齐和后台标题生成完成实机验证；完整测试 401 项通过。
- 2026-08-12：Slash 命令候选完成实机验证：候选筛选、描述对齐与中英文资源、Tab 唯一补全、候选清理和 Ctrl+C 退出均通过；Agent 测试 286 项通过。
- 2026-08-14：Dashboard 复核通过真实 Prometheus 数据验证全部 PromQL；Anthropic 归一化后完整测试 69 项通过（改动在 `chore/mcp-telemetry-tags` 分支）。
- 2026-08-21：工具进度与串行消费边界定向测试通过；完整 `InsightaAI.Agent.Tests` 327/327 通过。
- 2026-09-10：工具结果 Artifact 事件/日志透出实机验证：会话内读取大会话文件触发落盘，预览含 artifact 脚注；历史会话 25 条 artifact 引用与落盘文件一一对应。`AgentArtifactRoundTripTests` 等 29/29 通过。
- 2026-09-20：read_image 视觉工具实机验证：本地路径 + sinaimg URL + 中文 prompt 透传 + 未配置错误分支全部通过；glm-5.3-flash 实测收图。完整测试 598 项通过（新增 30 项）。
- 2026-10-03：输出收尾管线实机验证——researcher 子 Agent 空文本（thinking 截断）→ 指令重试 ×2 → 续写 ×2 → 收敛全链路；同日两个真实调研任务（孙燕姿/田馥甄横向对比）各触发 1 轮续写（output 11.6K/17.3K tokens）后 Completed，会话历史无空 assistant 消息、最终消息单条完整。全量测试 616/616。
- 2026-11-07：`AgentContextUsageChanged` 改名后全链路验证——构建 0 警告 0 错误，`insighta run` 实测估算帧（12.11%）与校准帧（15.32%）均携带新 wire tag，旧名消失；desktop 侧 8 文件同步改名，typecheck 三 workspace 全过、目标测试 32/32。双侧分别提交（主仓库 `2762a0e` / desktop `0fd1b65`）。
- 2026-10-08：IPC stdin 阻塞修复 roundtrip 实测通过（19.1s，7 项全 PASS）；会话级权限持久化实弹验证——run1 回 allowAlways 后 permissions.json 落盘，run2 resume 同会话 0 次 permission.request 且 bash 正常执行。全量测试 420/420（新增 8）。
- 2026-10-13：bash 超时兜底定向测试 4 项（超时终止+保留部分输出、外部取消 OCE、正常完成、BashTool 渲染）；`InsightaAI.Agent.Tests` 390/390、`InsightaAI.Agent.Cli.Tests` 103/103。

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

---

*由 Insighta 在 2026-07-17 凌晨创建，后续由元培与 Insighta 共同维护*
