# AGENTS Archive — 历史架构记录

> 2026-11-27 从 AGENTS.md「最新架构变更」「当前问题与改进方向」「最近验证」迁出的历史小节原文。AGENTS.md 中对应小节保留一行要点 + 指回本文件。结论性约定以 AGENTS.md 现行文本为准。

---

### 记忆存储路径变更（2026-08-06）（原文迁出 2026-11-27）

**决策**：SQLite 记忆库路径从 `~/.insighta/memory/memory.db` 改为 `~/.insighta/memories/memories.db`；会话级 MEMORY.md 从 `~/.insighta/memories/sessions/{sessionId}/MEMORY.md` 改为 `~/.insighta/sessions/{sessionId}/memories/MEMORY.md`。

**原因**：
- SQLite 库与 Markdown 记忆同归 `memories/` 目录，语义统一（`memory/` 单数过时）。
- 会话记忆目录归位到会话根目录 `~/.insighta/sessions/{sessionId}/` 下，与 ToolResultArtifactStore（`tool_results/`）等会话级资源并列；`SessionDirectory` 保留会话根目录语义供其他组件共享，Memory 通过自有 `memories/` 子目录存储，不占用根目录语义。

**实施**：`SqliteMemoryProvider` 默认库路径；`SessionMemoryHook` 拆分 `_sessionDir`（会话根目录）与 `_memoryDir`（`{_sessionDir}/memories`），MEMORY.md/metadata.json 走 `_memoryDir`；`SessionMemoryCompactStrategy` 跟随新结构读取；`InsightaAI.Memory.Migrator` 默认 database 同步更新。数据库迁移由用户自行处理（旧库数据需手动迁移，运行时首次打开新路径自动建空库）。

---

### WebFetch 内容提取（2026-08-05）（原文迁出 2026-11-27）

- `WebFetchTool` 使用 AngleSharp 解析 HTML，优先提取 `article`、`main` 或 `[role=main]`，并输出标题、描述、作者、发布日期和 canonical URL 等精选元数据。
- HTML→Markdown 由 `ReverseMarkdown` 完成；相对链接与图片 URL 在转换前解析为绝对地址。`format` 支持 `html`、`text` 和默认 `markdown`，未知值宽容回退 Markdown。
- `text` 格式以块级元素保留段落与列表换行；抓取阶段会剔除导航、页脚、脚本和常见交互控件，避免其占用 Agent 上下文。
- 后续优化：针对自定义 Web Components 的 Markdown 降级，以及文章尾部反馈、推荐资源等非正文区域的启发式过滤。

---

### 消息持久化顺序（2026-08-05）（原文迁出 2026-11-27）

- `ILoopContext` 的消息追加与持久化回调均为异步；Agent Loop 在继续生成前等待新增消息成功写入存储，避免 fire-and-forget 写入造成会话 JSONL 或历史记录缺失。

---

### CLI 用量展示：上下文占用图标调整（2026-08-06）（原文迁出 2026-11-27）

- `EventRenderer.ShowTokenUsage()` 的上下文占用展示由 🧠 改为 🪟（window emoji），避免被误认为记忆相关；标签随占用百分比着色（≥90 红 / ≥70 黄 / 其余绿）的逻辑保持不变。
- 曾评估过 BarChart 进度条与文本进度条方案，均因低百分比下视觉失衡被否决；最终保留「图标 + 百分比」的简洁形式。

---

### 工具权限预览：write_file 加入 diff 预览（2026-08-06）（原文迁出 2026-11-27）

- `ToolPermissionHook` 在 edit_file 之外，为 write_file 也提供执行前预览。
- 预览统一走 `ShowDiffPreview()`：write_file 以空串作为旧内容，diff 结果全为新增行（绿色 +），视觉与 edit_file 完全一致。
- 抽象的变更行统计（`+N` / `-N`）与 Panel 渲染逻辑由 edit_file 与 write_file 共用，避免重复实现。

---

### 工具权限确认国际化（2026-08-06）（原文迁出 2026-11-27）

- `ToolPermissionHook` 的权限确认 SelectionPrompt 完成国际化：标题、选项 Label 与工具调用提示语均走 `CliStrings` 资源（`ToolPermissionProceedTitle` / `ToolPermissionAllow` / `ToolPermissionAllowAlways` / `ToolPermissionReject` / `ToolPermissionWantsToUseFormat`）。
- 匹配逻辑从字符串 switch 改为枚举 `ToolPermissionChoice`，规避"本地化文本做 switch 匹配"失效的陷阱；沿用 ConfigCommand 的 `MenuChoice<T>` 模式——Value 稳定用于匹配，Label 本地化仅作展示。
- `MenuChoice<T>` 从 ConfigCommand 的 private record 提取为公共类型（`Models/MenuChoice.cs`），供各命令/ Hook 复用。
- Spectre markup 颜色标签（如 `[yellow]◆[/]`、`[cyan]...[/]`）留在代码侧拼接，资源值只含可翻译纯文本。
- 资源清单见 `docs/i18n/tool-permission-hook.md`。

---

### CLI 协议感知的多行输入（2026-08-11）（原文迁出 2026-11-27）

- `MultiLineTextPrompt` 将真实文本与编辑态投影分离；终端明确标记的粘贴在输入阶段折叠为 `[pasted N characters]`，提交给 Agent 和持久化层的始终是完整原文。
- 不再根据字符数或到达速度猜测粘贴；只有 bracketed paste 或原生输入协议的明确边界才会生成粘贴块，避免 IME 和快速输入被误折叠。
- Windows 优先使用 VT input + Win32 Input Mode，失败时回退到 Windows Console 输入源；通用 VT 输入源保留为跨平台路径。
- Shift+Enter / Ctrl+Enter 插入换行，Enter 发送；粘贴块在光标移动和删除时保持原子性。设计细节见 `docs/tools/multiline-paste-input-design.md`，实现提交见 `22c2147`。

---

### CLI 对话事件时间线（2026-08-12）（原文迁出 2026-11-27）

- 助手文本、工具调用、工具结果和用户交互不再伪装成同一层助手消息：`●` 表示助手文本片段，`○` 表示工具调用，缩进的 `⎿` 表示工具结果，`◆` 表示权限确认或 AskUser。
- `HangingIndentWriter` 只对显式换行增加挂起缩进，不向文本注入硬换行，保证助手消息在终端显示对齐且复制内容不变。
- 会话标题生成改为后台 best-effort 辅助任务，不再在 Usage 显示后阻塞下一个用户 Prompt。实现提交见 `5b60099`。
- 并行工具仍在 Start 后同时执行；终端只在对应 ToolEnd 按 `ToolCallId` 一次性渲染 `○` 调用和 `⎿` 结果。工具块按完成顺序追加，消除结果归属歧义；仍需补自动化渲染测试。
- Chat 输入以单行 `/` 开头时显示本地化命令候选与说明，精确匹配时隐藏；`Tab` 仅补全唯一候选。候选区随 Prompt 重绘清理，不写入聊天历史；`Ctrl+C` 正常退出 chat。

---

### web_search 进度接入与短工具渲染边界（2026-09-22）（原文迁出 2026-11-27）

- `WebSearchTool` 接入 `IToolProgressReporter`：请求前上报 `Status`（query/depth/max_results/topic），响应后逐条上报 `Output`（编号 + 标题 + URL）；`HttpClient` 走标准构造注入（当前工具未走容器装配，生产路径无参构造共享静态实例）。3 项单测覆盖上报序列。
- 实机验证发现短工具渲染边界：单次请求的工具在返回前一刻才集中上报结果行，`HandleToolEndAsync` 立即拆除 `Live` 窗口，`Output` 行机制上不可见；bash / delegate 可见是因为输出随执行持续产生。结论已写入设计文档"短工具的渲染边界"：短工具进度价值集中在 `Status`，结果清单应由 Tool End 预览承载，工具不得为渲染引入 sleep。
- 后续候选（暂缓）：`CreatePreview` 从透传 JSON 改为编号列表（同时改善 MicroCompact Preview 级 LLM 视图）；`web_fetch` 未接入进度。

---

### MCP 工具调用元数据管道（2026-07-21）（原文迁出 2026-11-27）

- `ToolResult` 新增 `Metadata` 属性（`IReadOnlyDictionary<string,object?>?`）
- `McpToolCallResult` 封装 `Text` + `IsError` + `Metadata`，替代 `IMcpConnectionPool.CallToolAsync` 的 `string` 返回值
- 两层填充：`SimpleMcpConnectionPool` 填 server 身份（`mcp.server.name`/`version`），`McpRegistry` 填本地配置元数据
- `ToolCallHandlerTelemetryWrapper` 统一消费 Metadata → `activity.SetTag`
- `AgentLoop.HandleMaxRoundsExceededAsync` 修复：传入 `snapshot` 而非 `context.Messages`

**遗留：** MCP Telemetry Tag 命名优化仍未完成；当前代码仍需核对 `mcp.server.description` 与本地配置语义，见 TODO.md #12

---

### CLI 配置启动时序（已完成）（原文迁出 2026-11-27）

`Program.cs` 在创建 Host 前加载 `CliConfig`，通过 `CliEnvironment` 应用 Bootstrap 环境变量，再初始化语言、日志和 Telemetry；`CliConfig` 实例通过 Host DI 传入运行时服务，不再由 `ChatApplication` 重复加载或修改进程环境。

目标是将配置分为两阶段：

```text
Bootstrap 配置 → Program.cs 初始化文化、日志、Telemetry 和 Host
Runtime 配置   → AgentFactory / ChatApplication 创建 Agent 和运行时服务
```

环境变量优先级统一为：进程环境变量 > `CliConfig.Envs` > 默认值。`CliBootstrap` 将启动前解析结果冻结为语言、Telemetry 开关和 OTLP endpoint，并由测试覆盖；Agent 运行时通过 Agent 自己的 ServiceProvider 注入环境读取器，避免依赖 CLI 的外部 Provider。

---

### Telemetry 会话级懒加载（2026-08-06）（原文迁出 2026-11-27）

**决策**：OpenTelemetry 初始化从启动流程移入 `ChatApplication.ExecuteAsync`，仅当真正进入 chat 会话时才创建 TracerProvider / MeterProvider（`using` 随会话结束自动 dispose）；`--help`、`config`、`sessions`、`skills`、`mcp` 等管理命令完全不初始化遥测。

**原因**：`INSIGHTA_TELEMETRY=1` 时 OTLP exporter 默认指向 `http://localhost:4317`，本机无 collector（端口未开放）时进程退出 dispose/flush 连接超时 ~4 秒，拖慢所有命令（`--help` 实测从 ~4.4s 降到 ~250ms）。遥测的真实消费方是 Agent 会话（ActivitySource `InsightaAI.Agent`），与命令解析无耦合，故将生命周期绑定到会话而非启动流程，避免"按命令名判断是否需要遥测"的字符串开关。

**实施**：`Program.cs` 删除 `InitTelemetry` 及其 OpenTelemetry using；`CliBootstrap` 通过 Host DI 注入 `ChatApplication`；`ExecuteAsync` 在 `ValidateConfig` 通过后创建 telemetry。兜底：OTLP exporter 设 `TimeoutMilliseconds = 1000`，collector 未启动时快速失败而非挂起 4 秒。

**效果**：关闭遥测时启动 ~250ms 与干净 baseline 一致；开启遥测时仅 chat 会话承担 exporter 连接开销，管理命令零遥测开销。

---

### Dashboard 复核与 Anthropic 归一化（2026-08-14）（原文迁出 2026-11-27）

- Insighta 独立复核 4 个 Dashboard（`docs/observability/observability-dashboard-review.md`），并用真实 Prometheus 数据验证了全部 PromQL；随后通过 `codex exec` 交 Codex 复核并实施修改（改动在 `chore/mcp-telemetry-tags` 分支，已提交）。
- **AnthropicAdapter.cs**：归一化 `TokenUsage.InputTokens = input_tokens + cache_creation_input_tokens + cache_read_input_tokens`，与 OpenAI/Gemini 口径统一（原实现 input 不含 cache，导致 dashboard 的 cache hit ratio 在 Anthropic 下失真）。OpenAI 口径为 `cached_tokens ⊆ input_tokens`；Anthropic 为互斥字段。
- **insighta-agent.json**：`Average rounds per turn` 去掉 `clamp_min(...,1)` 假值，分母为 0 时不绘制。
- **insighta-llm.json**：`Input : output token ratio` 按 `gen_ai_request_model` 分组。
- **复核教训**：短生命周期 CLI 进程的 counter 随进程重置，Skill Top 5 用 `max_over_time` 反映可见累计量是正确语义（`increase` 会跨进程归零），勿改回 `increase`。
- **遗留**：Agent Dashboard 只有 2 个面板（Round 延迟、rounds per turn），缺 Turn 指标与 context compaction/工具链长度/AskUser 频率等低基数指标；Jaeger Trace Drilldown 未做（Jaeger 数据源已配 `uid: jaeger`）。

---

### 工具结果 Artifact 事件与日志透出（2026-09-10）（原文迁出 2026-11-27）

- 问题：`AgentToolEndEvent` 原先只有 100 字符 `ResultPreview`，而 artifact 脚注拼接在投影预览尾部——落盘触发（>30KB 或 `PreferPersistence`）时脚注必被截断，事件消费者（CLI、Hook、日志）完全无法感知 artifact 的存在。
- 修复：`AgentToolEndEvent` 新增 `ToolResultArtifactInfo? Artifact`，由 `ToolCallExecutor` 从 `processed.State.Artifact` 填充；`Agent` 的 ToolEnd 日志追加 artifact id。模型侧回查链路（预览脚注 + MicroCompact placeholder）原本即通，本次补齐的是事件与日志层。CLI `EventRenderer` 渲染明确保持不动，消费能力留待后续。
- 新增集成测试 `tests/InsightaAI.Agent.Tests/AgentArtifactRoundTripTests.cs`：真实 Agent 读取 ~100KB 文件 → `JsonlMessageStorage` 持久化 → `ToLlmMessage` 恢复 tool 消息 → 凭 artifact 引用回查，定向测试 29/29 通过。
- 实机验证：会话内 `read_file` 读取 284KB `messages.jsonl` 触发落盘，模型侧收到行号化预览 + `[Full output saved as artifact ...]` 脚注；历史会话 25 条 artifact 引用与 `tool_results\` 落盘文件一一对应，链路闭合。

---

### 视觉工具 read_image（2026-09-20）（原文迁出 2026-11-27）

- 协议层：OpenAI Chat Completions 适配器将含 `ImageBlock` 的 user 消息序列化为 content parts 数组（`{type:"text"}` / `{type:"image_url",image_url:{url:"data:<media>;base64,..."}}`）；纯文本消息保持字符串 content，严格端点兼容不受影响。
- 领域层：`Agent/Vision/` 提供 `VisionOptions` / `IVisionService` / `VisionService`——本地文件与 http(s) URL 加载、扩展名优先 + Content-Type 回退的媒体类型判定、20MB 大小守卫、一次性视觉请求；`HttpClient` 走标准构造注入（可选参数，未提供时共享静态实例）。（2026-09-22 更新：移除 `HttpClientOverride` 测试后门属性）
- 工具层：`Tools/BuiltIn/VisionTool.cs` 对外名 `read_image`（参数 `source` + 可选 `prompt`，默认英文详述）；视觉服务未注册时显式报"未配置"，不静默降级到主模型。
- 装配：`AgentFactory.ConfigureServices` 统一调用 `AddBuiltInToolServices()` 注册容器服务（IFileSystem/IVisionService 等），并仅在 `CliConfig.VisionModel` 显式配置时注册 `VisionOptions`。注意：工具实例注册（`AddBuiltInTools`）与容器服务注册（`AddBuiltInToolServices`）是两条链，缺一会出现"工具可调用但服务解析为 null"——此类装配缺口单测测不出，需实弹验证。
- 配置：`CliConfig.VisionModel` + `config` 向导步骤 + CliStrings 双语资源；V2 候选（prompt 中文化、HEIC、大图降采样）见 `docs/TODO.md` #23。
- 验证：glm-5.3-flash 实测接受图片输入；本地路径 + URL + 中文 prompt 透传全部通过；新增 30 项单测，全量 598 通过。

---

### 输出收尾管线与 WasTruncated（fdddd61，2026-10-03）（原文迁出 2026-11-27）

- `AgentLoop.FinalizeTextResponseAsync` 统一文本收尾：MaxTokens 截断续写（`Prompts/continue-after-truncation.txt`，上限 `MaxContinuations = 16`）与空文本指令重试（`Prompts/continue-after-empty.txt`）共享同一循环；草稿仅存在于请求级投影，收敛后合并为单条助手消息，不消耗工具循环轮次。
- 统一 no-progress 止损：连续 `MaxNoProgressRounds = 2` 轮无可见正文增量即放弃；空文本归入该判定，不是独立重试概念。两个常量位于 `AgentLoop` 类顶部（字段区之前）。
- 开关：`AgentConfig.EnableOutputContinuation`（init，默认 false = 既有行为）；CLI 经 `INSIGHTA_OUTPUT_CONTINUATION` 环境变量接线（进程 env > CliConfig.Envs）。
- WasTruncated 语义 = **交付物完整性**：续写收敛后 false，仅最终响应仍被截断时 true；空文本止损不算截断。当前框架内零消费者（仅测试断言），候选消费者与过程性字段评估见 `docs/TODO.md` #24。
- 实测正常场景 1 轮续写即收敛（每次续写请求带完整 MaxTokens 预算）；16 是防病态循环的护栏，非推导值。

---

### Run 协议收尾：RunStarted 元数据与事件透传确认（2026-10-04）（原文迁出 2026-11-27）

- `run.started` 新增 `createdAt`（会话原始创建时间，ISO "O"）：`RunJsonlWriter.RunStartedAsync` 加参、`ChatSession.CreatedAt` 暴露、调用点传入。语义区分：envelope `timestamp` 是本次 run 启动时间（resume 会变），`createdAt` 是会话创建时间（resume 不变），UI 会话卡片用后者。RunProtocolTests round-trip 断言锁定，11/11 通过。
- compaction 事件确认直通：`AgentContextCompactedEvent`（strategy / pre-post tokens / messages 指标）已存在，`RunApplication` 对 AgentEvent 原样透传，run JSONL 自然携带 `$type=agentContextCompacted`；新增序列化测试锁定字段。设计文档"ContextCompacted 现走日志"的描述过时，已更正（`percho-fork-design.md` §6）。
- auto retry 事件 v1 丢弃（元培确认）：LLM Resilience OnRetry 保持 Warning 日志，不补独立事件。
- 中断恢复一致性（kill 后悬空 tool_call）分析定论、修复暂缓：`Agent.cs:616` 逐条即时落盘 + AgentLoop 落盘时序（assistant 先 → tool 结果后）→ 强杀窗口内悬空 → resume 时 OpenAI 400；修复方案为 `GetLlmHistoryAsync()` 投影层注入合成 tool 结果（实现过一轮后按指示回滚）；"进程活着 + 权限超时 Deny"场景已排除悬空。结论见 `docs/TODO.md` #25。
- 顺带确认：AgentLoop 全文件零 `OperationCanceledException` 捕获（待办"Hook 事件契约"的空白实证）；IPC 权限挂起不响应取消 token。

---

### CLI 配置命令面：非交互 config 子命令（43ab0f5，2026-10-09）（原文迁出 2026-11-27）

- `config get [--json] [key]` 与 `config set <key> <value>`：标量偏好键白名单（language / primary_model / secondary_model / vision_model / custom_instructions / max_tool_rounds / enable_builtin_tools / parallel_tool_execution）；`envs` / `security` / `models` 拒绝 CLI 写入并提示手工编辑——配置分层合并（默认值 < 配置文件 < 环境变量 < 部署覆盖）后的有效视图只在 C# 侧，桌面复刻合并语义必然漂移。
- `config provider|model list/get/add/set/remove`：非交互管理供应商与模型；`--json` 仅 list/get。add 拒绝已存在（set 做部分更新）；`model remove` 守护 primary/secondary/vision_model 引用；`provider remove` 守护 `{name}/` 前缀模型引用；`--adapter` 校验 KnownAdapters；model key 必须含 `/`；`--api-key` / `--api-key-env` 互斥。错误统一 stderr + exit 1。
- JSON 投影契约（`ConfigApplicationTests` 锁定 camelCase 字段名）：provider 的 `apiKey` 明文输出、空串归一化 null。决策（元培拍板）：配置文件本身明文落盘，CLI 掩码不构成真实保密边界，反而破坏桌面 UI 编辑回显——掩码职责归桌面 UI（眼睛输入框），LAN 远程场景由 LAN 投影层做字段过滤；终端人类可读输出保留 `***尾4`。`mcp` / `skills` 的 `--json` 仅挂在 list（scope 分组 sections 投影），变更类子命令以 exit code + stderr 为信号。
- 存储拆分：`CliConfig` 保存拆写 `config.json`（偏好 + AuthConfig）与 `models.json`（ModelEntry），首次保存自动迁移旧单文件（`MigrateModelsIfNeeded`），实机验证 13 模型 key 一致。
- **beta4 陷阱**：`SetHandler(handler, symbol)` 只做参数绑定、不注册 symbol——option/argument 必须显式 `AddOption`/`AddArgument`（`ConfigCommand.Bind` helper）；漏掉时帮助里无此参数且静默失效。后续所有新子命令都会踩。

---

### Percho 桌面工作台进展（2026-10-13）（原文迁出 2026-11-27）

- 桌面左侧边栏**会话列表与项目列表已可加载**（`sessions list --json` / `project list --json` 投影接入，projects-workdir 链路桌面侧打通）；**删除项目 bug 已修复**（`project remove`，2026-10-12）。
- **P2.3 历史回放主体已完成**（2026-10-12/13）：session replay（desktop `c72e2de`，`messages.jsonl` → SessionMessage 投影 + EISDIR 容错）、resume via registerHandle（`6845671`）、标题链路（run.started.title 有界生成 + `session_info_changed` 回填，desktop `25b0a02` / 主仓库 `2c7757a`，CLI 版本 alpha.5）。验收正常路径已通。
- **品牌重命名**：桌面 UI 文案 Percho → Insighta（`3a464d7`）；协议名不动（`@percho/*`、`window.PerchoUI`、`percho-lan-token`、`~/.percho/`）。
- **数据源决策（元培 2026-10-13）**：`~/.percho/daily` 旧数据不迁移，desktop 完全以 Insighta 会话为数据源。
- **遗留**：TODO #25 强杀后悬空 tool_call resume 400（分析定论、修复暂缓）。P2.5 设置域与 LAN 已完成，见「桌面工作台进展：模型选择、LAN 与用量环（2026-11-07）」。

---

### Bash 执行超时兜底（9a2e2dd，2026-10-13）（原文迁出 2026-11-27）

- `LocalShellExecutor` 默认 **120s**（`DefaultTimeout` 常量，构造可覆盖）：超时 `Kill(true)` 进程树 → 排空管道（5s 上限防挂）→ 保留已收输出，`ShellResult.TimedOut` 标记 + `ExitCode = -1`；外部取消语义不变（OCE 传播）。超时与取消共用 linked CTS 的一个 Kill 注册。
- `BashTool` 超时结果追加 `[timeout]` 行（指引拆小任务/后台运行），`Description` 声明 120s 上限。**每次调用级 timeout 故意不暴露**：超时是宿主策略，不可被模型参数绕过；配置化走 `CliConfig`/`AgentConfig` → 构造函数注入（未做，120s 暂够用）。
- 动机：桌面端（Percho）无人值守，挂死命令必须有兜底；percho-kernel-swap-design §7.2 P2.3 前置项。

---

### CLI 配置命令面：ConfigApplication 拆分（2026-10-15）（原文迁出 2026-11-27）

- `ConfigCommand` 退化为纯参数定义（symbol 声明 + `ConfigCommand.Bind` + `ExecAsync` 转发），全部语义校验、文件读写与呈现逻辑移入 `Apps/Config/ConfigApplication.cs`（sealed partial 实例类，DI 注册 `AddScoped<ConfigApplication>()`），交互向导在 `ConfigApplication.Interactive.cs`。测试改名 `ConfigApplicationTests`（断言未动）。
- 交互式 API key 输入走注入的 `ISecretPrompter`（`Apps/Config/SecretPrompter.cs`，`ConsoleSecretPrompter` 默认实现），`TryResolveApiKey` 不再直接摸 `Console`；非交互回退链：`--api-key` → `--api-key-env` → 可交互时 prompter 补问 → stdin 重定向时报 `API key required` exit 1。
- beta4 陷阱持续有效：`SetHandler(handler, symbol)` 只绑定不注册，option/argument 必须显式 `AddOption`/`AddArgument`（收口在 `ConfigCommand.Bind`）；>8 参数的 handler 走 `InvocationContext` + `GetValueForOption`（`ModelSetAsync`）。
- 验证：CLI 逐命令回归 27/27 PASS；`Environment.SpecialFolder.UserProfile` 不吃 `USERPROFILE` 环境变量（Windows 从注册表 ProfileList 解析），进程级配置隔离只能备份/恢复 `~/.insighta/{config,models,auth}.json`，勿再用假 HOME 方案。

---

### capture_screen 截图工具与 chat thinking 接线（2026-10-23）（原文迁出 2026-11-27）

- `capture_screen` 内置工具（V0，`ff9beae`）：截主显示器 → 落盘 PNG（默认 temp，`output` 可指定）→ 默认视觉模型分析 → 文字描述 + footer；`analyze=false` 仅返回路径供 `read_image` 回查。视觉未配置/分析失败**降级为"截图成功+说明"**，不整次报错——截图产物与分析解耦。
- `ScreenCaptureService`（`Vision/`）经 `IShellExecutor` 分平台，服务级 15s 超时，PNG IHDR 手解析尺寸，零图像依赖：Windows PowerShell GDI（**SetProcessDPIAware 必须先于 WinForms 程序集加载，顺序错时 150% 缩放静默丢 44% 像素**，脚本语句顺序由单测锁定）；macOS `screencapture -D 1 -x`（TCC 未授权可能 exit 0 无产物，无法程序化检测"只有壁纸"，错误附授权引导）；Linux 探测链 grim→gnome-screenshot→spectacle→scrot→maim→import（先查 DISPLAY/WAYLAND_DISPLAY 快速失败；探测到≠能跑，逐个回退，全败聚合 stderr）。
- 权限三条线：chat 审批名单（`AgentFactory` ToolPermissionHook）加入 `capture_screen`；run IPC 全工具审批自动覆盖（`IpcPermissionHook` 仅放行 ask_user）；run 默认模式无 hook（与 bash 同待遇）；子 Agent 白名单制天然排除。
- 拍板记录（元培）：命名 `capture_screen`；落盘 vs 内存字节选**落盘**（analyze 因此可拆）；Windows 用外部 PowerShell 编排而非 System.Drawing.Common（零新依赖）。设计文档 `docs/tools/capture-screen-design.md` 已按实现重写（V1 曾评估的"内存字节+一体分析"方案废弃，结论保留在文档调研节）。
- chat thinking 接线（`de4cdb2`）：`ResolveChatThinking` 按 会话 model_overrides → 全局 model_defaults 解析，`run --thinking` / sessions update 落盘的档位在 chat 不再被静默无视；`config get/set primary_thinking`，空串=清除档位回模型默认（复用 `RunCommand.TryParseThinking`）。
- chat `/model` 切换携带 thinking 档位（2026-11-08，TODO #29 收口）：`HandleModelSwitchAsync` 重建 Agent 时补 `ThinkingPreference = ResolveChatThinking(session, config)`（与启动/resume 同链）。决策：非 default 档位必须随切换覆盖——落盘侧切换只改 `Primary.Model` 保留 `Thinking`，重建不消费则档位静默丢失；新模型不支持当前档位时按既有设计显式报错不降级。探针验证：会话切到无能力目录条目的模型 + `thinking=deep` → resume 首轮报 `does not declare support for reasoning preference 'deep'`。同日补 welcome 档位展示：`ShowWelcome` 以 `Model: {model}/{thinking}` 显示合并后生效档位（default 也显式，null → default）。遗留（TODO #29）：chat 非交互 unhandled crash（管道 stdin）；chat 内 thinking 切换入口已于 2026-11-11 完成（见下节）。
- 测试：Agent 412/412（+22：CaptureScreenToolTests 9 + ScreenCaptureServiceTests 13）、CLI 141/141。macOS/Linux 真机验证待做；`insighta chat` 实弹调用一次以验证装配双链（2026-09-20 装配缺口教训）。

---

### chat `/model` 支持 thinking 档位与 markup 渲染加固（a47504a，2026-11-11）（原文迁出 2026-11-27）

- **命令形态**：`/model provider/modelId [thinking]`。缺省第三参时沿用 `ResolveChatThinking`（会话 override → 全局 model_defaults）；显式档位则直接用解析值。**落盘只写 `session.ModelOverrides.Primary.Thinking`，不触碰全局配置**——这是会话级切换。
- **切换前预检**：非 null 档位在释放旧 Agent 之前经 `ModelReasoningResolver.Supports()`（能力目录 + `models.json` 的 `reasoning` 部署覆盖）校验，不支持则报 `ChatThinkingUnsupportedFormat` 且**不切换**（不静默降级）。能力目录未收录的模型只接受 default，属既定设计。
- **关键陷阱**：`RunCommand.TryParseThinking("default")` 返回 `(null, true)`——null 语义是「清除 override 回落模型默认」，**不是** `ReasoningPreference.Default` 枚举值。按枚举判断会让 null 落入预检分支并在 `.Value` 抛 `InvalidOperationException`。当前实现用 `requestedThinking is { } preference` 区分。`ReasoningPreference` 枚举里虽有 `Default` 成员，但 null 才是「无档位」的正确表示。
- **`/model` 无参列表**：按 provider 分组（组间无空行）、当前模型整行绿色 + `← current` 标记。着色走 `ChatRenderer.ShowMarkup`，动态部分 `Markup.Escape`。
- **markup 渲染加固（同 commit）**：`ChatRenderer` 的 `ShowError/ShowInfo/ShowWarning/ShowSuccess` 原先把 message 裸拼进 `MarkupLine`——任何含 `]` 的内容（异常消息、用户输入、模型名）都会抛 `Encountered unescaped ']' token`。现四个方法内部统一 `Markup.Escape(message)`，样式标签留在 escape 之外；新增 `ShowMarkup(string)` 作为唯一的有意着色入口（调用方自负转义责任，当前仅当前模型高亮一处使用）；`ShowWelcome` 的 provider/model/thinking/sessionId 一并转义。
- **配套清理**：集中转义后，`SessionsCommand` 里 10 处历史遗留的 `Markup.Escape` 变成双重转义（用户会看到字面 `[[...]]`，其中 session title 是自由文本），已全部移除。**教训：把转义收敛到渲染层属于架构性改动，必须扫一遍存量调用点的防御性转义，否则从「崩溃」变成「显示错误」。**
- 验证：构建 0 警告 0 错误，CLI 测试 144/144。review 由 pi-coder 两轮完成（第一轮抓 resx 与 null/Default 语义，第二轮抓双重转义回归）。

---

### 桌面工作台进展：模型选择、LAN 与用量环（2026-11-07）（原文迁出 2026-11-27）

- **P2.5 设置域（模型选择与思考档位）已完成**：CLI 契约 `run --model/--thinking`、`sessions update`、`sessions list --json` 投影先行（Phase A，主仓库），桌面按方案 1 重构选择链路（Phase B，desktop `67ed0b7` 传 `--model-id` 等）。设计经 subagent 评审（3B/9M/6m/3n），交接与实施依据见 `docs/insighta-model-selection-handoff.md`（评审记录在 `insighta-model-selection-review.md`）。
- **LAN observer Phase 0-3 全部完成**（desktop 仓库 `c6181fe` → `2c59e7f`）：Phase 0 接线 Insighta 内核 → Phase 1 observer 完成 → Phase 2 移动端 E2E 验证通过（root cause A closed）→ Phase 3 ask_user 移植 LAN web。LAN 双渲染问题（种子/回放竞态）已根治：用户消息按源 id 判重（`5eaf6e3`），结案归档见 `e85c3f9`；文档在 desktop 仓库 `docs/insighta-lan-observer.md`。
- **用量环（context usage ring）已接线**（desktop `9b5b957`）：数据源为 CLI `agentContextUsageChanged` 事件（见下节），desktop 侧 event-mapper → bridge（`lastContextUsage` 缓存 + `getContextUsage`，resume 继承上一轮最后校准）→ shared session `context_usage` variant → renderer 环。CLI chat 侧不接线（维持现状），desktop 独享。改名同步提交 `0fd1b65`。

---

### AgentContextUsageChanged 事件：CLI 双来源占用推送（2fd8167 / 2762a0e，2026-11-07）（原文迁出 2026-11-27）

- `AgentContextUsageChangedEvent`（wire tag `agentContextUsageChanged`，由 `agentContextUsage` 改名而来，`2762a0e`；字段未变）：双来源占用推送——**请求前估算**（消息列表估算值，`AgentLoop.ContextUsageReportDeltaTokens = 50` 增量去抖，`isEstimated: true`）与**响应后校准**（LLM 返回 usage.input+output 真实值，`isEstimated: false`）。
- 字段：`contextTokens` / `isEstimated` / `availableInputTokens`（预算口径 = MaxContextTokens − ReservedForOutput，与 compaction 三级阈值同源）/ `maxContextTokens` / `usageRatio`（0-100）。JSON 里冗余的 `type: "contextUsage"` 属性来自 C# 事件属性，消费方不使用。
- 窗口来源链：`models.json` 的 `context_window` → `ContextBudget.Defaults`（无 glm 条目）→ 默认 128,000；desktop 可经 `--context-window` 显式传入（`config-service.ts` 仅在模型配置了窗口时传）。
- 验证：`insighta run` 实测双态帧（估算 12.11% → 校准 15.32%），desktop typecheck + 32 项目标测试通过。设计文档 `docs/architecture/context-usage-event-design.md`（v2 定稿 `7912842`）。
- 已知边界：`--thinking off` 对 effort 策略模型（如 glm-5.3-flash）直接 run.failed（能力目录只有 default/fast/balance/deep）；桌面侧 thinking 选项需按模型能力置灰。

---

### Subagent 可观察与 todo 路线定稿（2026-11-09；#35 已按路线 D+ 实施，见「todo 工具落地」节）（原文迁出 2026-11-27）

基于 `docs/references/percho-subagent-analysis.md` 五方调研（Percho/Pi/pi-subagents/Codex/DSH）定稿两条路线，条目见 `docs/TODO.md` #34 / #35：

- **总原则**：delegate 核心（静态预授权 + 独立子会话 + artifact + 深度 1）已建成，缺可观察性，全是接线（S1，2-3 天）；todo 零起步但协议简单（T1/T2，约 2.5 天）。排期 S1 与 T1 可交错 → T2 → S2。
- **S1**：`CliInsightaSubagentAdapter` 委派结果填 `ToolResult.Metadata`（agent/model/tokens/childSessionId/artifactsDir）→ desktop event-mapper 按 `extractSubagentRuns` 结构检测点亮 SubagentRunCard；子会话只读检视以 childSessionId 走现成 session replay（替代上游 sessionFile 裸路径）。
- **S2**：per-agent deny patterns（`SubagentDefinition` 声明字段 → 子 Agent `DenyRules`）+ 权限拒绝原因枚举化（超时/断连/宿主崩溃三态 fail-closed）。
- **todo 设计定案（已被推翻，留档）**：此节为 2026-11-09 旧案"工具结果即态"（todo 进消息流）。2026-11-11 设计评审 v2.6 拍板路线 D+（todos.json 状态文件 + Layer 4 注入），以实现为准，见「todo 工具落地与实弹验收」节；推翻理由与五路线对比见 `docs/architecture/todo-tool-design-review.md` §3。
- **不做清单**：message-board 协作、完整 activation 树、FleetView 编排面板、background 委派变体（`run --profile` 协议在，按需启用）、OS 沙箱（远期）。五方对比反证强制深度 1 正确（DSH 亦需 maxDepth 限深）。

---

### delegate_batch 并行委托（2026-11-09，d57b0db 已合入）（原文迁出 2026-11-27）

- `BatchDelegateTool`：1-10 路原子委托一次调用，每路独立子会话与结果，单路失败（如上游限流）不传染成功路，失败路单独 `delegate` 补跑即可；`DelegationToolNames` 是委派族工具名单一事实来源（防子代理深度逃逸）。
- 实测：3 路并行启动间隔 ~6ms、总耗时 ≈ 最慢单任务（2.9× 收益）。限流结论修正：上游是滚动速率窗口而非固定并发上限（4 并发曾挂 3，同日混合编组 4 并发全过）。

---

### 千问模型推理能力条目（2026-11-13，方案 A 落地）（原文迁出 2026-11-27）

- 起因：元培给出千问平台 thinking 文档，要求更新相关模型的推理强度映射。核对发现**文档协议与实际接线不一致**——文档讲的是 OpenAI 兼容协议，而本机 `qwen` provider 是 `adapter=anthropic`（`token-plan.maas.qianwenaiapi.com/apps/anthropic`）。能力目录按 `(adapter, model_id)` 建键，所以条目必须落 anthropic，OpenAI 那套 `enable_thinking` / 顶层 `reasoning_effort` 不适用。
- 平台事实（Anthropic Messages）：强度旋钮是 `output_config.effort`，`thinking.budget_tokens` 已标注**即将废弃**；`qwen4-max-preview` / `qwen3.8-max` / `qwen3.8-flash` 默认 `xhigh`，可选 `xhigh`/`medium`/`low`，`max`/`high` 映射为 `xhigh`；三者均混合思考模式、默认开启，可 `thinking:{type:"disabled"}` 关闭。
- 卡点：`AnthropicAdapter` 的 Effort 分支发 `thinking:{type:"enabled"}` + **顶层 `reasoning_effort`**（当初为智谱 GLM-5.3 端点实测验证的形状），仓库内无 `output_config` 支持 → 只加 effort 映射等于假映射。故拆成 A（纯数据）/ B（改适配器），元培拍板先 A、B 记备忘。
- A 已落地：能力目录新增三条 `anthropic/qwen*`，`strategy: none` + `supported: [default, off]` + `off → thinkingDisabled`。`off` 可用，`fast/balance/deep` 仍显式报错不静默降级。`glm-5.3` / `glm-5.3-flash` 现有 `low/high/max` 且无 off 的映射与文档一致，未改动。
- B 见 `docs/TODO.md` #39（wire 形状区分方式、映射建议 `fast→low / balance→medium / deep→xhigh`、`minimal` 在 Anthropic 侧不可用、可选前置探针）。
- **教训**：目录按 `(adapter, model_id)` 建键这步是对的，真正的雷区是适配器把 wire 形状硬编码成单一供应商形状。新增模型条目前必须先核对该 provider 实际使用的 adapter 与对应协议文档，不能拿同名模型的另一种协议文档直接套。

---

### run 通道 × 策略收束（Step 3，f034d1f，2026-11-13）（原文迁出 2026-11-27）

- `RunPermissionMode` 枚举删除无替代：通道是入口固有属性（chat=Terminal / run=Stdio）不可选；策略（Default/FullAccess）驱动审批；工具可用性归 profile/capability——三轴正交。
- run 恒全量 host 池，ask_user 按策略二选一（Default 真 IPC ask / FullAccess no-op）；过渡态裁剪名单 `NonInteractiveDeniedTools`（16 个）整体删除，"安全只读批处理"由现有 explorer/researcher 模板表达（选项 A 拍板，不新增 reader 模板）。
- Default 且无宿主（stdin 未重定向）启动即快速失败；stdin-task 允许性按策略换键（FullAccess 保留管道传 task，显式 UTF-8 解码保留）。
- profile 隐含 FullAccess，仅与显式 `--permission-policy default` 互斥；permissions.json AllowAlways 跨档位继承（SecurityPolicyHook deny 仍每次评估）。
- 策略解析链两级 `--permission-policy > Default`，刻意不入 config.json（full_access 风险自担语义要求每次显式决策）。
- 决策细节 D1-D8 见 `docs/architecture/run-channel-policy-convergence-design.md`；desktop 侧已接线 `--permission-policy`（2026-11-16 确认）。

---

### Subagent 正向投影与 adapter 单例化（①②，55ca548 / 2e43b62，2026-11-13/16）（原文迁出 2026-11-27）

- ① 正向投影：`CliAgentRuntime.CreateSubagentToolPool(definitionId, toolNames, hostPool, allowedToolNames)` = `toolNames ∩ hostPool − DelegationToolNames.All`，adapter 与 run profile 投影共用。委派族在子 registry 结构性消失，深度限 1 由结构保证而非黑名单；`ExcludedToolNames` 委派族条目随之删除；null toolNames 按空白名单防御。
- ② adapter 单例化：core 增不透明标记 `ISubagentHostTemplate`，`SubagentInvocationContext.HostTemplate` 携带 per-assembly 模板；CLI `CliHostTemplate(AgentCreationOptions)` 类型化解包。`CliInsightaSubagentAdapter` 只持应用级服务（runtime 级 `??=` 缓存），无状态、delegate_batch 并行安全；真应用单例仅被 IAgentFactory Scoped 生命周期阻塞，可无损升级。
- 实例隔离决策不变：`CreateHostToolPool()` 每次返回独立实例（含 FileReadState），父子不共享可变工具状态。

---

### Subagent 审批透传（③，da31aec，2026-11-16）（原文迁出 2026-11-27）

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

---

### Subagent 实时状态通道 + Details 落盘（#34 S1-P2，d60002a，2026-11-16）（原文迁出 2026-11-27）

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

---

### 工具面收束：放行档接线 + write_todo 改名 + delegate 合并（2026-11-19）（原文迁出 2026-11-27）

- **放行档接线**：`AgentOwnToolNames` = whereami / search_memory / write_todo，`IpcPermissionHook.RequestAsync` 与 `SubagentPassthroughHook` 显式消费常量集豁免审批（此前仅 chat 敏感名单天然合规，run IPC 全量 gate 与 cli-runtime-foundation-design §2.1 不符）。search_memory 经评估入档（只读自省，定义放宽为"自身状态 + 只读自省"）；**ask_user 不入档**——协议冗余豁免（自身即 ask.request 通道）与无副作用豁免语义不同，且其可用性随策略变化与"MUST NOT trim"契约冲突；名字收敛为 `AskUserTool.ToolName` 常量，两 hook guard 保持独立。档位契约 = "在场则不得裁剪/不得审批"，**不是无条件进基础池**（search_memory 按记忆能力条件注册，CliAgentRuntimeTests 据此修正）。
- **todo_write → write_todo**：与 write_file/read_file/edit_file 的 verb_object 惯例对齐；`TodoToolNames.Write` 常量值 + 三个 prompt 资产（core-instructions / todo-context / todo-context-summary）+ 全部消费点同批更新。desktop 实时链路（agentTodosChanged + todos.json 直读）与工具名无关，零改动。
- **delegate 合并**：旧单条 `DelegateTool` 删除，`BatchDelegateTool` 改名 `DelegateTool`（工具名 `delegate`，`delegations` 数组 1..10，schema 补 minItems/maxItems）。契约（`IAgentDelegationHandler` + `AgentDelegationRequest{AgentId,Task,ParentContext}`）迁至 `Tools/AgentDelegation.cs`；`DelegationToolNames.All = [delegate]`，深度 1 结构性排除自动收敛。**单条透传**：`DelegationOutcome.RawResult` 保留子代理原始 ToolResult，count==1 直接返回（文本/artifact/IsError 与旧单条字节级一致，无批式标签）；执行统一走批机制——单条也过共享并发闸门（修复旧漏洞：主代理并行发多个单条 delegate 曾绕过 4 并发上限）。单条 progress 快照带 index=1 + queued→running（旧单条 fact-driven 无 index）。
- **desktop（另库，先落兼容）**：reducer start 占位改**数组优先**（`delegations` → N 槽；扁平 `{agent_id,task}` 仅旧单条回放兜底），`isInsightaDelegateToolName` 保留双名识别历史。progress/end 路径本就按 details 形状消费不判名（元培确认 §5 已接线）；start 占位是唯一判名点，合并前必须修。新增 3 项合并契约测试，相关 55 项 + shared/backend typecheck 绿。
- **验证**：Agent 496 / Cli 221 / Subagents 92 全绿；实弹双场景 PASS（`D:\temp\verify-tool-surface.py`）——whitelist 三工具执行零审批帧；delegate 单条 detailsRuns=1 / 双条 detailsRuns=2，11 帧 index 快照 queued→done，passthrough 配置下子代理审批 source 标记正确。
- **教训**：① 契约迁移必须 `git show` 对照原文，凭摘要记忆写 record 形状导致编译失败（AgentDelegationRequest 实为 required init 属性 + ParentContext，进度经 context 传递而非独立参数）；② run JSONL 的 agent 事件包裹在 `type=agent.event` 信封的 `event` 字段，progress 载荷字段名是 `progress` 不是 `update`——验证脚本两处踩坑；③ 测试迁移后首轮 8 失败根因是执行 helper 仍调旧工具名（注册表已无 delegate_batch），类名/常量改完还要扫调用字面量。

---

### delegate 缺省克隆：ad-hoc 子代理（2026-11-19，元培验收通过）（原文迁出 2026-11-27）

- **语义**：`delegations[].agent_id` 改可选——省略 = 基于主代理模板克隆临时子代理（`dynamic-subagent-designs.md` 档 1 最简形态：base 就是主代理自己）；**id 拼错是硬错误**（错误列 `Available: ...` 清单供模型自纠），绝不静默 fallback 到克隆；非 CLI 宿主模板显式报 "Ad-hoc cloning requires a CLI host template"。
- **ad-hoc 定义**（`CliSubagentDelegationHandler.BuildAdHocDefinition`）：内部 id `adhoc-{8位}`（session 布局 + passthrough 审批 source 标记有意义）、**ToolNames 显式全池**（正向投影对 null 防御成空白名单，不能省）、Model null → 跟随 primary、`IncludeProjectInstructions` 默认 true（带 AGENTS.md，即"克隆主代理"）、MaxToolRounds 子代理默认 15；**不写 catalog**。
- **显示名与内部 id 分离**：`SubagentRunDetail.Agent` → `string?`（序列化 WhenWritingNull 省略字段）→ desktop 卡片回落 **Worker N** 占位（既有防御逻辑，desktop 零改动）；CLI progress 的 SlotReporter 对无名槽不加 `[agentId]` 前缀；多路聚合标签显示 `[adhoc]`。内部 id 不进显示层。
- **能力面提示**：克隆体 = 全宿主工具池 − 委派族（比任何具名白名单子代理都宽），Silent 配置下直接放行——这是显式决策非缺陷；工具描述引导"具名定义通常更精简对口，匹配时优先用，缺省克隆留给没有合适具名定义的场景"。
- 验证：Subagents 96（+4）/ Agent 496 / Cli 221 全绿；实弹验收通过（元培确认 desktop Worker N 显示效果）。

---

## 最近验证（历史条目迁出 2026-11-27）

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
