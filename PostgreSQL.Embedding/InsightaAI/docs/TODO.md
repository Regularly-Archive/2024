# InsightaAI Agent - 待办事项

> 愿景与期待详见 [VISION.md](VISION.md)

## 代码重构

### X. CLI 配置向导本地化与子命令拆分

**现状：**
- `config` 命令已从单入口大循环，拆分为子命令：`config provider`、`config model`、`config language`。
- 新增 `CliStrings` 资源类与 `CliStrings.resx` / `CliStrings.zh-CN.resx`，提示文案统一抽取。
- `ConfigCommand.cs` 新增泛型菜单辅助方法：`PromptMenu<TAction>`、`PromptSelection`、`SelectAdapter`。
- 新增枚举：`ProviderAction`、`ModelAction`、`LanguageAction`、`AdapterAction`，替换硬编码字符串。
- 新增基础本地化键：`CommonBack`、`CommonNone`、`CommonDefault`。

### X.1 ChatCommand 全命令国际化（已完成）

**完成内容：**
- [x] 整理 5 个 CLI 命令的国际化资源清单（`docs/i18n/`）
- [x] `CliStrings.resx` / `CliStrings.zh-CN.resx` 新增 41 个 `Chat*` 资源条目
- [x] `CliStrings.cs` 新增 21 个非格式化 Key 的静态属性
- [x] `ChatCommand.cs` 30 处硬编码字符串替换为 `CliStrings` 引用
- [x] `ChatRenderer.cs` 5 处硬编码字符串替换为 `CliStrings` 引用
- [x] `EventRenderer.cs` 6 处硬编码字符串替换为 `CliStrings` 引用
- [x] Spectre.Console markup 标签整体存入 resx，翻译时保留标签
- [x] `ask_user` 工具 `question` 参数增加 `Markup.Escape` 防护
- [x] 构建通过，0 Error / 0 Warning，202 个单元测试全部通过

### X.2 Chat Slash 命令候选与补全（已完成）

- [x] 由 `ChatApplication` 集中定义 `/model`、`/compact`、`/clear`、`/exit`、`/quit` 的命令元数据。
- [x] 单行 `/` 前缀实时显示候选；精确匹配、多行、普通文本和折叠粘贴时隐藏。
- [x] 候选展示命令和 `ChatSlashCommand*Description` 本地化说明，命令列固定宽度对齐，输入与候选之间保留空行。
- [x] `Tab` 对唯一候选补全；带参数命令自动追加空格，其他场景保留制表符输入。
- [x] 修复候选重绘时旧行多于新行造成的索引越界；修复 `Ctrl+C` 被误作空输入而无法退出 chat。

### 1. 摘要服务统一（优先级：中）

**问题描述：**
`TraditionalCompactStrategy.GenerateSummaryAsync` 和 `SessionMemoryHook.GenerateAnchoredSummaryAsync` 存在重复代码。

**重复内容：**
- LLM 请求构建模式（Model、MaxTokens、Temperature、ToolChoice=None）
- 错误处理逻辑
- `ExtractSummary` 方法（提取 `<summary>` 标签内容）

**当前状态：**
- [x] TraditionalCompactStrategy 已添加 `ExtractSummary` 方法
- [x] 创建公共 `ISummaryService` / `SummaryService`
- [x] SessionMemoryHook 改用 `ISummaryService.UpdateAsync`
- [x] TraditionalCompactStrategy 改用 `ISummaryService.SummarizeAsync`
- [x] 全量和增量摘要统一共享结构模板
- [x] 检查 `FinishReason`，MaxTokens 时执行激进压缩重试
- [x] 摘要失败时不覆盖已有 Session Memory、不提交无效 TraditionalCompact

**最终方案：**
在 `Context/Summary` 下建立独立服务，集中负责请求构建、模型解析、摘要提取、完整性校验、错误处理和重试；调用方只负责提供消息并消费 `SummaryResult`。

### 1.1 会话标题生成（已完成）

- [x] `ISummaryService.GenerateTitleAsync` 根据首条用户消息生成简短标题
- [x] 独立 `session-title.txt` Prompt，同语言输出且禁用工具
- [x] 标题请求与首轮 Agent 请求并行，不阻塞主要生成流程
- [x] 标题生成与保存作为后台 best-effort 任务，Usage 显示后不等待它完成，下一轮 Prompt 立即可用
- [x] 推理模型输出预算从 256 tokens 起步，MaxTokens 时扩容到 512 tokens 重试
- [x] LLM 失败时使用首条用户输入降级，Unicode 安全截断到 30 字符
- [x] JSONL/PostgreSQL 使用 `UpdateSessionTitleAsync` 原子更新标题
- [x] `insighta sessions` 展示 Title 列
- [x] 覆盖全量、增量、MaxTokens、标题规范化和 fallback 的单元测试

---

## 架构设计

### 2. Agent 依赖注入（优先级：高）

**已完成：**
- [x] 新增 `TiktokenTokenEstimator`（基于 Microsoft.ML.Tokenizers）
- [x] Agent 双构造函数支持：旧构造函数（手动注入）+ 新构造函数（IServiceProvider）
- [x] 旧构造函数内部构建私有 ServiceProvider（Singleton 注册）
- [x] HookContext 和 ToolExecutionContext 移除 LlmClient，统一通过 Services 解析
- [x] SessionMemoryHook 改用 `context.Services?.GetService<ILlmClient>()`

**当前约定：**
- [x] Agent 实现 IDisposable，释放旧构造函数创建的 ServiceProvider
- [x] Agent 私有 Provider 只支持 Singleton/Transient，当前不支持 Scoped；见 `architecture/agent-service-lifetime.md`
- [ ] 未来若确有 DbContext 等 Scoped 需求，先定义 Host / Chat Session / Turn 作用域边界，再重新设计容器关系，不在现有 Agent Loop 中局部加 `CreateScope`

---

### 2.1 CLI 配置启动阶段与运行阶段分离（优先级：高）

**问题描述：**
语言、Telemetry 和 OTLP endpoint 等配置需要在 `Program.cs` 初始化 CLI 文化、日志和 OpenTelemetry 之前生效，同时 Agent 运行时只能访问当前 Agent 的服务集合。

**进展：**
- [x] 增加 CLI 启动初始化阶段，在创建 Host 前加载并应用 Bootstrap 环境变量
- [x] 区分 Bootstrap 配置与 Agent/Chat Runtime 配置
- [x] 统一配置读取，`CliConfig` 通过 Host DI 复用
- [x] 明确优先级：进程环境变量 > `CliConfig.Envs` > 默认值
- [x] 提取 `CliBootstrap`，覆盖配置应用、进程环境优先级及语言、Telemetry、OTLP endpoint 默认值的启动前解析测试

---

### 3. SessionMemoryCompactStrategy 与 TraditionalCompactStrategy 统一

**已完成：**
- [x] 两个策略统一使用 `compacted-context.txt` 模板
- [x] `CreateBoundaryMarker` 统一为模板渲染

**待优化：**
- [ ] `SplitMessages` 方法可以提取到 `CompactionHelper`
- [x] `EstimateMessagesTokens` 方法已提取为 `TokenEstimatorExtensions` 扩展方法
- [ ] `StripImages` 方法可以提取到 `CompactionHelper`

---

### 4. AgentBuilder 与 AgentFactory 生命周期一致性（已完成）

`AgentBuilder` 现在负责 Agent 级服务组合：构造时注册 `AgentConfig` 和默认 `ToolRegistry`，`WithXxx()` 覆盖显式依赖，`ConfigureServices()` 提供扩展注册点，`Build()` 创建当前 Agent 专属的 ServiceProvider。`Agent` 负责释放该 Provider。

- [x] 构造函数中默认注册 `ToolRegistry`
- [x] 增加 `ConfigureServices(Action<IServiceCollection>)`
- [x] `AgentFactory` 通过 `AgentBuilder` 完成服务组合，不直接创建 Provider
- [x] 保留旧的显式构造函数，兼容现有调用方

---

### 5. 上下文用量显示（优先级：中）

**问题描述：**
用户希望在 Tokens Usage 显示区域增加上下文用量百分比，类似内存占用，通过预估当前消息列表的 token 总数和可用输入预算做对比。

**已完成：**
- [x] 创建 `TokenEstimatorExtensions` 扩展方法（放在 `Extensions` 目录）
- [x] 替换 `TraditionalCompactStrategy` 和 `SessionMemoryCompactStrategy` 中的 `EstimateMessagesTokens` 方法
- [x] `IContextManager` 接口新增 `MaxContextTokens` 属性
- [x] `ContextManager` 实现 `MaxContextTokens` 属性
- [x] `AgentResult` 新增 `EstimatedContextTokens`、`MaxContextTokens` 和 `AvailableInputTokens` 字段
- [x] 压缩阈值与 CLI 占用率统一使用 `AvailableInputTokens`（上下文窗口减输出预留）
- [x] `AgentLoop.cs` 填充新字段
- [x] `EventRenderer` 显示上下文用量百分比（带颜色：绿<70%、黄70-90%、红>90%）

---

## 代码质量

### 5.1 SessionMemoryHook 代码清理

**已完成：**
- [x] 删除死代码 `Truncate` 方法
- [x] 提取公共方法 `ExtractMemoryInBackground`
- [x] 空 catch 块增加日志
- [x] `LoadMetadataAsync` 增加异常处理
- [x] 修正 `CreateOrUpdateMetadata` 拼写错误

**待优化：**
- [ ] `CreateOrUpdateMetadata` 增加字段 fallback 逻辑（当字段为空时自动修正）

---

### 6. Telemetry 防御性与规范化（优先级：中）

**问题描述：**
OpenTelemetry 插桩代码存在防御性不足和指标维度不一致问题。

**子项：**

6.1 `CurrentRoundContext` 安全索引（低风险）
- **位置**: `TelemetryLlmClient.cs`、`TelemetryToolCallHandler.cs`
- **问题**: 直接使用字典索引 `CurrentRoundContext[_agentId]`，若 `AddTelemetry()` 未先调用会抛 `KeyNotFoundException`
- **修复**: 改用 `TryGetValue`，未命中时记录非 parented 的 Activity

**当前状态：** 已完成（2026-08-05）。`ToolCallHandlerTelemetryWrapper` 和 `LlmClientTelemetryProxy` 均已改用 `TryGetValue` 兜底，字典缺失（如测试环境未挂 round hook）时降级为无父 span，不再抛 `KeyNotFoundException`。该问题在修复 `AgentFactoryTests.CreateAsync_Should_Expose_AgentServices_To_Tools` 时暴露并一并修复。

6.2 `LlmRequestDuration` 标签维度不一致
- **位置**: `TelemetryLlmClient.cs` `RecordMetricsAndTags`
- **问题**: `LlmRequestDuration` 直方图 Record 时只传了 duration，未携带 `gen_ai.adapter`、`gen_ai.system`、`gen_ai.request.model` 标签，导致无法按模型维度做细粒度分析
- **建议**: 统一使用与 Counter 相同的 TagList，确保 histogram 维度与 counter 一致

**已完成：**
- [x] 第 5 点已修复：`TelemetryToolCallHandler` catch 块补充 `gen_ai.tool.is_allowed` 标签
- [x] 第 5.1 点已修复：`LlmRequestDuration` metric 名从 `insighta.llm.request.duration` 改为 `gen_ai.client.operation.duration`
- [x] Token counter 命名统一为 `gen_ai.client.tokens.input/output/cache_hit`（保持独立 counter 结构，仅改前缀与 OTel GenAI 对齐）
- [x] `LlmRequestDuration` 使用带模型和供应商维度的标签记录

---

### 6.3 修复已有测试失败（优先级：中）

**问题描述：**
历史上存在 9 个相关测试失败，目前已修复并纳入完整 Agent 测试集。

**失败清单：**
- [x] 4 个 `SessionMemoryCompactStrategy` 相关测试
- [x] 5 个 `SessionMemoryHookLlm` 相关测试

---

## 功能特性

### 6.4 Memory 轻量化索引（核心链路已完成）

**已完成：**
- [x] `SqliteMemoryProvider` 使用 SQLite FTS5 `trigram` 作为运行时记忆主存储，并提供 Markdown 历史迁移工具
- [x] `ActiveMemorySnapshot` 将 `CoreEntries` 与按任务召回的 `ActiveEntries` 分离，并在一个用户 Turn 内复用
- [x] `search_memory` 与自动活跃召回记录粗粒度 `AccessCount` / `LastAccessedAt`；Core 常驻注入不计数
- [x] 排序以 FTS 词法相关性为主，频率和近期访问分别最多提供 10% 与 5% 的乘法修正
- [x] 快照由 `FormatAsString()` 负责 Prompt 文本化，消除名称与摘要的截断重复
- [x] 自动快照要求至少 3 个查询片段、2 个命中且 50% 覆盖；短而宽泛的输入允许只注入 Core
- [x] `MemoryManager` 将候选的入选/淘汰原因、命中数与覆盖率写入本地 Debug 日志，不记录输入或记忆正文

**待处理：**
- [ ] 基于真实会话校准自动注入门槛，避免通用项目历史挤入快照
- [ ] 收紧身份查询的兜底策略：当前 `explicit_type` 会放行全部 `User` 候选；应改为依赖少量 Core 用户画像，普通 User 记忆仍按相关性筛选
- [ ] Memory Update/Delete 授权：`UpdateMemoryAsync` / `DeleteMemoryAsync` 当前只按 `memoryId` 操作，尚未验证调用方 `userId`。暂不修复；后续先定义 Team memory 的项目成员授权模型，再为 Private 校验 `existing.UserId == userId`，并为 Team 校验项目成员权限。不得以调用方可传入的 project 字符串代替授权。

**设计文档：** [memory-index-optimization-design.md](memory/memory-index-optimization-design.md)

---

### 7. Tool Result Lifecycle v2（优先级：高）

**问题描述：**
大型工具结果（如读取大文件、大范围搜索）会迅速消耗上下文窗口，导致压缩频繁触发。

**设计方案：**
将工具结果作为具有独立数据生命周期和上下文生命周期的资源管理，由 Runtime 统一持久化并按 `Full → Preview → Placeholder → Removed` 渐进降级，工具仅定义语义化投影。

**已完成：**
- [x] Phase 1: Core Infrastructure
  - `ToolResultRetentionLevel`、`ProcessedToolResult`、`ToolResultArtifactInfo` 模型
  - `IToolResultProjector` 工具语义投影接口
  - `ToolResultProcessor` + `ToolResultArtifactStore` 统一处理链
  - `Message.ToolResultState` 结构化生命周期状态
  - Message 与 Storage 结构化状态贯通
- [x] Phase 2: Built-in Tool Projectors
  - `FileReadTool` Projector — 200 行预览
  - `GrepTool` Projector — 文件名 + 匹配数量
  - `BashTool` Projector — 头尾各 50 行
  - `WebFetchTool` Projector — 5000 字符预览
  - `WebSearchTool` Projector — 10000 字符预览
- [x] Phase 3: MicroCompactStrategy Refactoring
  - `Full → Preview → Placeholder → Removed` 状态推进
  - ToolCall/ToolResult 成对删除，并保留同一 Assistant 消息中的其他并行 ToolCall
  - 两阶段压缩：先在消息副本试算，只有 token 或消息数量实际下降时才提交
  - `/compact auto` 按优先级逐个尝试，跳过无收益策略
  - 45% / 65% / 80% 阈值，压缩后级联到 L2/L3
  - 压缩阈值与 CLI Usage 统一使用可用输入预算
- [x] 事件与日志透出：`AgentToolEndEvent.Artifact` 携带 `ToolResultArtifactInfo`，ToolEnd 日志记录 artifact id；CLI 渲染暂不消费

**待优化：**
- [ ] Phase 4: Testing & Polish
  - [x] 单元测试：原始结果落盘、状态推进、消息配对删除、存储恢复
  - [x] 集成测试：大文件读取 → 持久化 → 重新读取（`AgentArtifactRoundTripTests`）
  - [x] CLI 显示截断/持久化状态——决定不实现（2026-09-21）：交互终端保持结果区简洁，不渲染截断提示；`AgentToolEndEvent.Artifact` 字段保留，供 `insighta run` JSONL 等非交互消费者使用，需要完整结果时直接读取 artifact 文件
  - [ ] 监控指标：截断频率、持久化频率
- [ ] Phase 5: Cleanup & Documentation
  - [ ] Tool Result Artifact 生命周期清理（正常退出 + 异常退出）
  - [ ] 性能基准测试
  - [x] 移除 `InterceptionResult`、`TruncationContext`、`Intercept()` 和冗余 `ToolTruncationStrategy`
  - [x] 更新生命周期 v2、压缩、Memory 与项目入口文档；旧设计标记为历史文档

**当前设计文档：** [tool-result-lifecycle-design-v2.md](tools/tool-result-lifecycle-design-v2.md)
**历史设计文档：** [tool-result-truncation-design.md](archives/tool-result-truncation-design.md)

---

### 8. ESC 打断 LLM 生成（优先级：中）

**问题描述：**
用户在 Agent 生成回复时无法中断，必须等待生成完成。

**已完成：**
- [x] `ChatCommand.ExecuteAgentAsync` 创建 `CancellationTokenSource`，传入 `RunStreamAsync`
- [x] 后台 `Task` 监听 ESC 键，触发 `cts.Cancel()`
- [x] 循环体内显式 `ThrowIfCancellationRequested()` 补充 `WithCancellation` 时机不足
- [x] `catch (OperationCanceledException)` 调用 `EventRenderer.ShowInterruptedAsync()` 显示中断提示
- [x] 中断后不保存未完成的助手消息，避免 LLM 下轮重复生成
- [x] `PromptUser()` 前清空输入缓冲区，防止 ESC 残留泄漏到 prompt
- [x] `finally` 块确保 ESC 监听任务退出

**待优化：**
- [x] Spectre.Console `Status` spinner 与 `Prompt` 冲突：`StopThinkingAsync` 增加 150ms 等待渲染循环退出；`ThinkingEndEvent` 和 `AgentRoundEndEvent` 确保 spinner 在工具权限提示前停止
- [ ] Spectre.Console `Status` spinner 运行时 `Console.KeyAvailable` 可能不稳定，考虑替换为不接管终端的实现
- [ ] 取消流程单元测试

---

### 9. -c/--continue 恢复最近会话（已完成）

**问题描述：**
用户希望快速恢复当前工作目录的最近一次会话，无需手动查找 session ID。

**已完成：**
- [x] `SessionRecord` 新增 `WorkDir` 字段，记录会话所属工作目录
- [x] `IMessageStorage.CreateSessionAsync` 新增 `workDir` 参数
- [x] `JsonlMessageStorage` 和 `PostgresMessageStorage` 实现 `GetLastSessionForWorkDirAsync`
- [x] `ChatCommand` 新增 `-c`/`--continue` 选项，自动恢复当前目录最近会话
- [x] `Program.cs` 支持 `insighta -c` 自动补全为 `insighta chat -c`
- [x] `ChatSession.CreateAsync` 传递 `workDir`

---

### 10. OpenAI Responses API reasoning 事件支持（优先级：高）

**问题描述：**
`OpenAIResponseAdapter` 缺少 `response.reasoning_text.delta` 和 `response.reasoning_text.done` 事件处理，导致 thinking spinner 无法正常停止。

**已完成：**
- [x] `ParseStreamEvent` 新增 `response.reasoning_text.delta` → `ThinkingDeltaEvent`
- [x] `ParseStreamEvent` 新增 `response.reasoning_text.done` → `ThinkingEndEvent`
- [x] `EventRenderer.HandleStreamEventAsync` 新增 `ThinkingEndEvent` 处理，调用 `StopThinkingAsync()`

---

### 11. 工具调用 ID 一致性修复（优先级：高）

**问题描述：**
`HandleOutputItemDone` 使用 `item.id`（output item ID）作为工具调用 ID，而 `HandleOutputItemAdded` 使用 `item.call_id`，导致 `LlmStream.BuildResponseFromEvents` 去重失败，同一工具调用被添加两次（第二次参数为空）。

**已完成：**
- [x] `HandleOutputItemDone` 改为优先使用 `call_id`，与 `HandleOutputItemAdded` 一致
- [x] 移除 `LlmStream.BuildResponseFromEvents` 中的 `seenToolCallIds` 去重逻辑，去重职责统一交给 Agent 层

---

### 12. MCP Telemetry Tag 命名清理（优先级：低）

**问题描述：**
`ToolCallHandlerTelemetryWrapper` 消费 `ToolResult.Metadata` 后，MCP span 上出现语义重叠的 tag：

| 来源 | tag | 问题 |
|------|-----|------|
| MCP SDK | `mcp.client.transport` | 与我们的 `mcp.server.transport` 重复 |
| MCP SDK | `mcp.client.description` | 与我们的 `mcp.server.description` 重复 |
| 我们的 Registry | `mcp.server.description` | 值来自本地 `McpServerConfig.Description`，非 server 自报，放 `mcp.server.*` 下语义有误导 |

**建议方案：**
- `McpRegistry` 中 `mcp.server.description` → `mcp.config.description`
- `McpRegistry` 中移除 `mcp.server.transport`（MCP SDK 已有）
- `SimpleMcpConnectionPool` 保持来自 server `initialize` 握手的 `mcp.server.name`/`mcp.server.version`，并确认 description 是否应归入 server 身份

**当前状态：** 尚未完成。当前连接池仍输出 `mcp.server.description`，需要完成 tag 分层并补充测试。

**最终 tag 分层：**
- `mcp.server.*` — 远端 server 身份（连接池层，来自握手）
- `mcp.config.*` — 本地配置（Registry 层）
- `mcp.client.*` / `mcp.method.*` — SDK 运行时（保持不变）

---

### 13. Agent 事件与 Hook 生命周期整理（优先级：高）

**生命周期定义：**
- `Session`：持久化聊天会话，可包含多次用户交互
- `Turn`：一次 `RunStreamAsync`，完整处理一条用户输入
- `Round`：Turn 内的一次 LLM 推理及其工具调用
- 当前不引入 `TurnId`；单条事件流天然对应一个 Turn，继续使用 `SessionId` 关联持久会话

**已完成：**
- [x] `AgentSessionStart/End` 统一重命名为 `AgentTurnStart/End`
- [x] `IAgentEventHook` 生命周期方法同步调整为 `OnAgentTurnStartedAsync` / `OnAgentTurnEndedAsync`
- [x] Telemetry span 与标签从 session 生命周期语义调整为 turn
- [x] 串行和并行工具执行均改为在全部 `ToolEnd` 事件之后发送 `AgentRoundEndEvent`
- [x] Hook 触发移到 `yield return` 之前，消费者提前退出不丢失 Hook 工作
- [x] 四个 Trigger 方法统一为 fire-and-forget 并行调度（`SafeInvokeHookAsync`）
- [x] 移除 `OnHookError` 静态事件，Hook 异常仅写日志
- [x] Agent 注入 `ILogger<Agent>`，`Debug.WriteLine` 替换为结构化日志
- [x] `Agent.LogEvent()` 记录 TurnStart/End、RoundStart/End、ToolStart/End、Error、ContextCompacted
- [x] CLI 层通过 Serilog 配置文件日志（`~/.insighta/logs/{date}.log`）
- [x] `list_skills` 工具供 Agent 运行时查询可用技能

**待处理：**
- [x] `AgentEventHookContext.Event` 改为不可变事件快照，消除共享可变 Context 在 fire-and-forget Hook 中的竞态
- [x] 新增 `IUserPromptEventHook`：用户消息接收后的 fire-and-forget 观察点，记录用户输入日志；合规拦截留待独立的可等待接口
- [x] 接入 `AgentErrorEvent` 异常生命周期：LLM `ErrorEvent` 唯一映射为 Agent 级错误事件，不再透传；触发错误 Hook 与日志后以 `Failed` TurnEnd 收束，且不写入空助手消息
- [ ] 明确取消/中止场景（`DoneReason.Aborted`、`OperationCanceledException`）的 Agent 事件契约
- [ ] 真正的 Chat Session 创建、归档、删除事件由会话存储或应用层负责，不放入 `AgentLoop`

---

### WebFetchTool 内容提取优化

**已完成：**
- [x] 使用 AngleSharp 选择主内容区域（`article` / `main` / `[role=main]`），并提取精选页面元数据。
- [x] 使用 ReverseMarkdown 转换 HTML 为 Markdown，转换前将相对链接和图片地址规范化为绝对 URL。
- [x] `format=text` 按块级元素保留段落、标题和列表换行。
- [x] 过滤导航、页脚、脚本及常见交互控件，减少网页 UI 噪音。

**待处理：**
- [ ] 为自定义 Web Components（例如 `<bread-crumbs>`）提供 Markdown 降级或移除策略。
- [ ] 对文章尾部反馈、相关推荐和其他资源区增加启发式过滤，且避免误删正文。

---

### 14. Agent 安全增强：DenyList 与敏感文件保护（优先级：中）

**问题描述：**
Agent 可执行 Shell 命令、读写文件、搜索内容，当前缺少用户可配置的安全防线。两个目标：
1. `AgentConfig` 添加 `DenyList`，拒绝 `rm -rf`、`Remove-Item` 等危险操作，规则可自定义。
2. 敏感文件保护：`.env`、配置文件、`.ssh` 私钥等含机密内容不应被 Agent 直接读取。

**威胁模型：**
`read_file` / `grep` 有显式路径参数（可精确拦截），但 `bash` 是"任意代码执行"逃逸通道，命令内容检测无法完全约束（可无限变形）。目标界定为"防止敏感内容进入 LLM 上下文 + 防止结构化工具直接触碰敏感路径"，而非阻止 bash 执行本身。

**配置链路（职责分离）：**
```
CliConfig (config.json) ←最终配置链路─ AgentFactory 映射 → AgentConfig ←数据传播链路─ SecurityPolicyHook (IToolHook)
```

**拦截语义：强制拒绝，不提供交互放行。** 交互确认是 `ToolPermissionHook` 的职责；DenyList 是预先声明，命中即拒绝并返回明确错误。放行 = 用户改 `CliConfig` 删规则。

**纵深防御分层（推荐第一版范围 L1+L3）：**
- L1 结构化工具层：`read_file`/`grep`/`write_file` 按路径精确拦截（可靠）
- L2 bash 命令内容启发式：只拦直白写法（拦不住变形）
- L3 bash 输出打码：`OnAfterExecutionAsync` 扫 stdout，命中敏感模式替换为 `[REDACTED]` 再交给 LLM（兜底防泄漏进上下文）
- L4 最小权限执行：`IShellExecutor` 换 Docker/沙箱（根治，独立大工程，单独立项）

**Phase 1：DenyList（已完成）**
- [x] `AgentConfig` 加 `DenyRules`（`DenyRule(Pattern, DenyMatchMode)`，模式 exact/glob/regex）
- [x] `CliConfig.SecurityConfig.DenyList` + JSON 映射（`security.deny_list`）
- [x] `SecurityPolicyHook`（`IToolHook`，由 CLI `AgentFactory` 在交互权限 Hook 前注册）实现三种模式匹配
- [x] 规则命中不可被 Allow always 绕过；Phase 1 仅匹配 bash 的 `command`
- [x] 单元测试 + 集成测试
- [ ] 内置默认高危规则清单（暂不新增，保留待决策）
- [ ] 补充 `BashTool.IsDangerousCommand()` 的分层语义注释与定向测试：它是不可配置的工具级底线，不是默认 DenyList

**Phase 2：敏感文件保护（约 0.5~1 天）**
- [ ] `SecurityConfig.SensitivePaths`（glob 模式：`**/.env`、`**/.ssh/**`、`~/.insighta/config.json`）
- [ ] L1：按路径拦截 `read_file`/`grep`/`write_file`（解析 arguments 中 file_path/path 参数）
- [x] L3：`ToolResultProcessor` 在 artifact、投影和 ToolEnd 预览前统一脱敏，不依赖无法替换结果的 `OnAfterExecutionAsync`；`read_file` 行号包装及 Windows `CRLF` 在匹配前归一化、输出后恢复原换行风格
- [x] JSON 格式保真：`read_file` 的行号包装使完整输出不是 JSON，但 `SensitiveLine` 匹配带引号 JSON 键时保留字符串 value 的双引号和尾部逗号（`"key": "[REDACTED]"`），而不是输出未加引号的占位符。
- [x] 脱敏占位符写入保护：`write_file.content`、`edit_file.old_string` 与 `edit_file.new_string` 含 `[REDACTED]` 时明确拒绝，避免模型把脱敏展示文本落盘。
- [ ] 扩展格式化脱敏：YAML 完整语法（当前为键值风格）、TOML 与专用配置格式；继续保留通用文本兜底
- [ ] 链式命令拆分检测：暂缓。简单按 `;`、`&&`、`|` 切分无法正确处理 PowerShell/Bash 引号、管道和子表达式，不能作为安全边界。

**待决策：**
- [ ] DenyRule 匹配对象：整条命令规范化匹配（Phase 1）还是拆解命令 token（Phase 2）
- [ ] 内置默认规则清单范围
- [ ] L2 启发式检测阈值
- [ ] L4 沙箱执行器是否立项（Docker 还是受限用户）

**设计文档：** [agent-security-design.md](security/agent-security-design.md)

---

### 15. CLI 并行工具调用的结果归属渲染（已完成）

**问题描述：**
开启 `ParallelToolExecution` 时，事件可能按“多个 `AgentToolStartEvent` 连续到达，再按完成顺序到达多个 `AgentToolEndEvent`”的顺序输出。此前 `EventRenderer` 在 Start 时立即输出调用、End 时只输出缩进结果，导致多个结果在视觉上都会像是最后一个工具的子节点。

**实施：**
- [x] `ToolStart` 时按 `ToolCallId` 缓存调用信息，不立即写入终端历史。
- [x] `ToolEnd` 时按 ID 取回调用，将 `○ tool(args)` 与 `  ⎿ result` 作为一个完整块输出。
- [x] 不采用 ANSI 光标回写已输出行：自动换行、终端滚动、权限/AskUser 交互插入及不同终端的光标行为会导致定位不可靠。
- [x] 工具仍在 Start 后并行执行；终端仅按完成顺序追加完整块，因此视觉上像同步输出，但不改变执行并发度。

**后续：**
- [x] 单元测试：串行延迟输出、并行完成顺序反转、工具错误与缺失 Start 的降级显示。
- [ ] 补充权限/AskUser 交互插入场景的渲染测试（该交互由 `ChatApplication` / `ToolPermissionHook` 输出，不经过 `EventRenderer`）。

---

### 16. Token 用量归属与审计（优先级：中）

**目标：** 精确统计每个用户、会话和模型的 LLM token 消耗，同时避免向 Prometheus 写入高基数的 user/session label。

- [ ] 在 `Agent/Usage/` 定义 `UsageRecord`、`UsageQuery`、`UsageSummary` 与 `IUsageStore`
- [ ] 新增 `AgentContext.UserId`，将用户与会话归属带入所有 LLM Round
- [ ] 提供 `SqliteUsageStore`；CLI 注入默认 `~/.insighta/usage/usage.db`
- [ ] Agent Loop 在收到每轮最终 `TokenUsage` 后同步持久化，不依赖 Telemetry
- [ ] 补齐 Session / User / Model 聚合查询与可靠性测试
- [ ] 新增 `insighta usage` 查询命令
- [ ] 单独决策会话删除与 usage 审计记录的保留/级联删除策略

**设计文档：** [usage-accounting-design.md](tools/usage-accounting-design.md)

---

### 17. 可观测性 Dashboard 拆分与复核（已完成）

**背景：** 原 Overview Dashboard 承载全部指标，Agent/LLM 细节混杂。昨日日报目标为拆分出独立的 Agent 与 LLM Dashboard，并复核查询语义。

**已完成：**
- [x] 拆出 `insighta-agent.json`（Round 延迟 p50/p95、平均每 Turn Round 数）与 `insighta-llm.json`（按模型的请求量、p50/p95 延迟、输入/输出 Token、cached/uncached、Token rate、input:output ratio）
- [x] Overview 保持健康摘要（turns / requests / cache hit ratio 三个 stat）
- [x] Insighta 独立复核全部 4 个 Dashboard，用真实 Prometheus 数据验证 PromQL（见 `observability/observability-dashboard-review.md`）
- [x] Anthropic 归一化：`InputTokens = input_tokens + cache_creation + cache_read`（`AnthropicAdapter.cs`），与 OpenAI/Gemini 口径统一，修复 Anthropic 下 cache hit ratio 失真
- [x] rounds per turn 去掉 `clamp_min` 除零假值（分母为 0 不绘制）
- [x] input:output ratio 按 `gen_ai_request_model` 分组
- [x] 完整测试 69 项通过（`chore/mcp-telemetry-tags` 分支）

**复核中驳回的修改（保持原样）：**
- Skill Top 5 的 `max_over_time` 是正确语义：短生命周期 CLI 进程 counter 随进程重置，`increase` 跨进程归零；`max_over_time` 反映可见累计量
- Tools Top 5 的 `$__range` 是用户可选范围，非 bug
- `histogram_quantile` 不加 `{le="+Inf"}` 兜底（会只保留最后一个桶破坏分位数计算）

**遗留：**
- [ ] Agent Dashboard 补充 Turn 指标（当前仅 2 个面板）
- [ ] 评估 context compaction 指标：用于长会话压缩健康分析；当前暂不埋点，待 Memory/压缩校准阶段确定语义与展示方式。
- [ ] 评估每 Turn 工具链长度：当前事件契约无法在 TurnEnd 可靠取得工具调用数；暂不扩展事件模型或引入聚合状态。
- [ ] 评估 AskUser 频率：可在工具包装器低成本统计，但当前不新增行为指标，待确认自主性分析需求后再实施。
- [ ] Jaeger Trace Drilldown 未做（Jaeger 数据源已配 `uid: jaeger`，dashboard 无 drilldown 链接）

---

### 18. Agent Invocation 与受限 Subagent（优先级：中）

**目标：** 以 `Invocation` 作为一次独立 Agent 工作单元的统一术语，让 Orchestrator 的 Agent 节点和未来的 Subagent 工具共享标准 Agent 构建、运行、释放和取消链路。

- [x] Invocation 通用契约迁至 `InsightaAI.Agents.Subagents`，不在 `Agent` 核心暴露 `AgentConfig`
- [x] CLI 内部 adapter 复用 `AgentFactory`；宿主负责工具、Skill、MCP、Hook、Memory、Telemetry 与安全策略装配
- [x] Session 存储已补充 `ParentSessionId` / `ParentInvocationId`；仍需单独决策父会话删除后的保留策略
- [x] 新建 `InsightaAI.Agents.Subagents`：定义 `SubagentDefinition`、`ISubagentCatalog`、`ISubagentAdapter` 与 `SubagentDispatcher`
- [x] Orchestrator 的 `NodeExecutor` 改依赖 `SubagentDispatcher`，移除 `Agent/Invocation` 依赖
- [x] CLI 提供 `CliInsightaSubagentAdapter`；Definition 只能收紧工具、CLI 保留安全配置主导权
- [x] Subagent 采用静态预授权：不注册交互式 `ToolPermissionHook`，始终保留 `SecurityPolicyHook`
- [x] 子 Agent 的 Skill、MCP、Memory 工具组统一映射为 `AgentConfig.ExcludedToolNames`；基础设施保留在 DI，项目指令作为独立 Prompt 选项
- [x] 实现全局 `LocalSubagentDefinitionStore` 与 `ISubagentDefinitionStore` CRUD 契约；提供 reviewer / explorer / planner 模板
- [x] CLI 提供 `subagents list/init/create/remove/validate`，只依赖 Store 抽象而不绑定本地文件系统
- [x] 建立独立 `InsightaAI.Agents.Subagents.Tests` 项目，覆盖 dispatcher 与 local catalog
- [x] CLI 主 Agent 注册核心 `delegate` 工具，通过本地 Catalog 委派，最大深度为 1
- [x] 提供最大深度为 1、权限只能收紧、结果先脱敏且完整 artifact 落盘的核心 `delegate` 工具
- [x] 子 Agent 强制并行工具执行：`AgentFactory` 在 `ApplyProfile` 返回后强制 `ParallelToolExecution = true`，不继承主 Agent 的 UI 串行约束；2026-08-27 真实委派验证并发生效
- [ ] 以工具白名单实现 CLI `Explorer` Profile；不以 Prompt 代替只读约束

**设计文档：** [agent-invocation-design.md](architecture/agent-invocation-design.md)

**当前边界：** 第一阶段只实现 Insighta 内部 adapter。外部 Codex / Claude Code 暂缓接入，未来以新的 Definition 类型和 adapter 扩展，不将未确定的外部 CLI 协议写入公共契约。

**后续：** 可观察闭环（delegate 结果 Metadata 透出 → desktop SubagentRunCard）与 per-agent 权限收紧已在 #34 定稿（2026-11-09），本条目不再重复展开。

---

### 19. 通用工具进度报告（优先级：中）

**目标：** 为所有长运行工具提供执行期的旁路进度流。工具只报告原始状态或输出增量；Runtime 统一负责脱敏和有界事件分发，前端 `ToolProgressWindow` 统一负责窗口保留、节流和展示。该机制不改变最终 `ToolResult`，也不将过程文本放入 LLM 上下文。

- [x] 定义 `IToolProgressReporter`、`ToolProgressUpdate`、默认空实现与 `AgentToolProgressEvent`
- [x] 改造工具事件汇流，使 progress events 可从 `RunStreamAsync()` 产出，并在分发前脱敏
- [x] CLI 实现 `ToolProgressWindow`，按 `ToolCallId` 更新固定进度窗口；非交互式输出保留原有 Tool End 渲染
- [x] 接入 bash 与 `delegate`
- [x] 串行 Tool Call 使用逐工具事件 channel；仅在前一 `ToolEnd` 被事件消费者推进后启动下一 Tool Call，避免最终结果与下一工具权限确认交叠
- [ ] 在真实交互终端回归 `Live` 进度与权限确认：CLI 使用串行工具执行；并行工具与交互 Prompt 的组合仍不受 Spectre.Console 支持
- [ ] 后续评估 MCP progress notification，并为其他长运行工具补阶段性状态或 Heartbeat
- [ ] desktop 工具输出流式展示：当前 `agentToolProgress` 纯文本（bash 逐行输出、web_search 结果行等）被 event-mapper 完全丢弃，desktop 看不到工具运行时进度。S1-P2 只消费带 details 的结构化快照（子代理卡片），纯文本维持丢弃；流式展示是独立后续项（reducer 通用 delta 路径已有，需验证渲染 + 带宽门控）
- [ ] 单独设计 detached/background process 的 Job / Process Handle 模型，不依赖 shell `&`

**设计文档：** [tool-progress-reporting-design.md](tools/tool-progress-reporting-design.md)

---

### 20. `insighta run` 非交互入口与外部 CLI Agent 子代理（优先级：中）

**目标：** 让 Insighta 可被非交互调用（互操作入口），并让 Codex / pi / Claude Code 等第三方 agent 通过其 CLI 非交互模式（`codex exec` 等）成为 Insighta 的子代理。两个方向共享同一套进程边界基础设施。

**背景：** 内部 Subagent 链路（会话隔离、静态预授权、脱敏、artifact、并行执行）已于 2026-08-27 真实验证完成，满足 `agent-invocation-design.md` §外部 Agent 边界"先以内部 Subagent 验证"的前置条件。

**`insighta run`（先行）：**

- [ ] 新增 `run` 命令：`insighta run "task"` / stdin 管道；one-shot 默认新会话，`--session <id>` 续接
- [ ] `--profile <subagent-id>` 复用全局 Subagent Definition（白名单、指令、maxToolRounds）——definition 升格为可独立调用的能力档案，进程内 `delegate` 与进程间 `run` 消费同一份定义；`--allowed-tools` 留作临时任务后门
- [ ] 输出协议：stdout JSONL 事件流（工具调用、进度、每轮 usage、最终结果），`--pretty` 面向人类；这是相对 `codex exec` 的后发优势
- [ ] exit code 语义：0 成功 / 1 失败 / 专用码区分预算耗尽与取消
- [ ] 非交互权限默认值（待拍板，倾向受限）：无 profile 时给保守只读白名单，扩权靠 `--profile` 或显式 flag，不做默认全量 + `--yes` 模式
- [ ] Definition 增加 `executionMode: in-process | process`；进程内为默认，进程间仅用于故障隔离、模型隔离（父会话临时切换的模型不传递给子 agent）与 L3 并行 DAG 场景

**ExternalCliAgentAdapter（随后）：**

- [ ] 新增 `ExternalCliAgentDefinition`：command / args（如 `codex exec --json --sandbox workspace-write`）/ sessionPolicy（one-shot | resume）/ workspace（isolated | inherit）/ timeoutSeconds / maxOutputBytes
- [ ] 进程管理：kill 进程树取消、超时硬停、防孤儿进程；stdout 增量经 `IToolProgressReporter` 转发（delegate 已有转发机制）
- [ ] 结构化输出解析：`codex exec --json`、`claude -p --output-format json` 等各家 schema 由 adapter 分别适配
- [ ] 会话续接：外部 session ID 存入 invocation 记录，与 ParentSessionId 同级可回查
- [ ] 结果走 `PreferPersistence`：完整输出 artifact 落盘 + preview 投影 + 脱敏，复用现有边界
- [ ] 更新 `agent-invocation-design.md` §外部 Agent 边界：明确外部 agent 的信任边界 = 进程边界 + 工作区隔离 + OS 沙箱；Insighta 的 deny list 对外部进程内部行为无效，属已知边界而非缺陷

**设计文档：** [agent-invocation-design.md](architecture/agent-invocation-design.md)

---

### 21. Anthropic thinking budget 与 `max_tokens` 协调（待决）

2026-09-08：已完成产品层 `default` / `fast` / `off` / `balance` / `deep`、打包模型能力目录、`CliConfig.models.*.reasoning` 完整部署覆盖与 CLI 请求解析。Adapter 不再按模型名推断关闭协议；未知模型仅允许 `default`。当前仍保留下述 Anthropic 预算 P1，不能因离线序列化测试通过而宣称已修复。详见 `architecture/llm-reasoning-control-handoff.md` 顶部修订。

**背景：** Anthropic 及其兼容厂商会随模型和 API 版本在 manual `budget_tokens`、原生档位与 adaptive thinking 间切换。产品层仍固定为 `default` / `fast` / `off` / `balance` / `deep`；遵循 KISS，每个精确模型或部署在能力目录中只选择 `none`、`effort` 或 `budget` 一种策略。即使供应商允许预算与档位组合，当前也不表达或序列化该组合。

**待决策略：**

- [ ] 先按官方文档和真实请求确认每个目标模型/API 版本选用 `none`、`effort` 或 `budget`，以及对应请求体 schema；能力目录记录单一策略和显式映射，Adapter 不得猜测模型名。
- [ ] `Budget` 才协调 `max_tokens`：仅在该策略所用 API 要求 `budget_tokens < max_tokens` 时验证；调用方未显式设置上限时再评估余量策略，显式限制不静默扩大。
- [x] 保持 `ReasoningConfig` 的 `Effort` / `Budget` 互斥结构；能力目录已增加 `strategy`，Resolver 已校验 strategy 与映射类型一致。
- [ ] 为 Anthropic Budget、Anthropic Effort、Gemini Effort 和不支持模型分别补请求序列化与验证测试；GLM 额度恢复后补 Anthropic 兼容端点真实回归。
- [ ] GLM 加入能力目录前，先确认其 native effort 值域（包括 `max`）；当前通用 `ReasoningEffortLevel` 不应通过模型名推断或隐式映射来伪造这一档。
- [x] `CliConfig` 的 reasoning 子 schema 已校验式反序列化：`ModelReasoningCapability` 与 `ReasoningConfig` 拒绝未知字段，避免如 `off-mode` 被静默忽略并在下次 `Save()` 时永久丢失；其余 `config.json` 区域仍保持前向兼容（源自 2026-09-08 review P1-4）。
- [x] 能力目录已向用户显式标注「fast/balance/deep 仅 OpenAI 系可用」：见 [model-reasoning-configuration.md](model-reasoning-configuration.md) 的内置支持矩阵与覆盖语义。
- [x] `ModelReasoningCapabilityCatalog.LoadDefault()` 使用进程级 `Lazy<T>` 缓存打包目录，主 Agent 与子 Agent 共享同一不可变解析结果（源自 review P3-7）。
- [x] 移除无生产消费者的 `ReasoningOffPolicy.ResolutionKey`；`ReasoningOffPolicy.RecordTelemetry()` 只记录当前 `Activity` 的 `insighta.reasoning.off_resolution`，用于诊断请求翻译而非证明服务端行为（源自 review P3-8）。
- [x] 产品层档位已定为「用户意图表达」：`fast` / `balance` / `deep` 允许供应商间采用不同原生机制，不承诺等价质量、预算或延迟；见 `architecture/llm-reasoning-control-design.md` §4 与 `model-reasoning-configuration.md` 的 Product preferences。
- [x] 收窄当前阶段目标：暂不提供 CLI 思维档位切换；产品偏好已按模型能力解析，未知模型不猜测或静默降级。内部摘要辅助请求可安全回退 `default`，不等同于用户请求降级。
- [x] 收紧 `LlmRequest.Reasoning`：已设为 `private init`，通过 `LlmRequest.WithResolvedReasoning()` 与 Adapter 前的 `ILlmRequestMiddleware` 受控写入已解析原生配置；Adapter 入口拒绝未解析的非 `default` 偏好，`ProviderOptions.Custom` 顶层禁止 reasoning 控制字段。

**相关文件：** `src/InsightaAI.LLM.Anthropic/AnthropicAdapter.cs`、`docs/architecture/llm-reasoning-control-design.md`

---

### 22. 辅助任务推理成本控制（下一阶段）

**目标：** 保持主 Agent 使用模型默认推理行为；为不直接决定用户任务质量的内部辅助任务优先请求 `off`，减少不必要的推理 token 和延迟。当前不增加用户配置、`/thinking` 命令或运行时切换入口。

**边界：** 仅内部辅助任务可在模型能力未知时从 `off` 回退 `default`，主 Agent 和未来用户显式偏好仍须在不支持时明确失败，不能静默降级。

- [x] 盘点所有 LLM 调用点：主 Agent Loop 与子 Agent / Orchestrator `TaskPlanner` 都直接影响用户任务质量，保持模型默认行为；仅 `SummaryService` 的会话标题、完整摘要与增量摘要属于内部辅助任务。当前未发现独立的记忆提取、会话维护、分类或标签 LLM 调用点。
- [x] `SummaryService` 的标题与完整/增量摘要直接使用 `ReasoningPreference.Off`，并显式允许内部请求在能力未知时回退 `default`；当前只有两处，允许重复，不另引入策略抽象。
- [x] 现有 middleware 测试覆盖未知模型仅对内部请求回退 `default`，以及显式请求不共享该降级语义；SummaryService 测试覆盖标题和两类摘要请求。
- [ ] 评估低基数诊断：记录 `applied` / `fallback` / `unsupported`，不把 model、prompt、session 或 user 写入 Prometheus label；未确认收益前不新增仪表盘。
- [ ] GLM 额度恢复后，执行真实 Anthropic 兼容端点的辅助请求回归，验证关闭映射与流式结果。

**后续阶段：**

- [x] 提供用户级 `reasoning_preference` 配置，并将其映射到主 Agent 的 `AgentConfig.ReasoningPreference`；默认仍为 `default`。（2026-10-23 完成：`config get/set primary_thinking`，chat 按 会话 model_overrides → 全局 model_defaults 解析）
- [ ] 提供 CLI `/thinking`，支持查看当前偏好并在会话内显式切换 `default` / `fast` / `off` / `balance` / `deep`；不支持时给出能力目录中的明确原因。
- [ ] 研究自动按任务难度选择档位的策略与可解释性；在没有可观测性数据和用户可控覆盖前，不自动启用。
- [ ] 按供应商文档和真实请求逐模型扩大能力目录，保持未知模型只允许 `default` 的安全默认值。

---

### 23. 视觉工具 read_image（V1 已完成，2026-09-20）

**目标：** 让 Agent 具备图像理解能力：主模型可调用 `read_image` 分析本地或网络图片，由独立的视觉模型完成多模态推理。

**V1 已完成：**

- [x] OpenAI Chat Completions 适配器多模态序列化：user 消息含 `ImageBlock` 时 content 为 parts 数组（`text` / `image_url` data URI）；纯文本保持字符串，不破坏严格端点兼容
- [x] `Agent/Vision/`：`VisionOptions`（模型引用 + ClientFactory + 20MB 上限）、`IVisionService`、`VisionService`（本地/URL 加载、扩展名优先 + Content-Type 回退的媒体类型判定；HttpClient 标准构造注入）
- [x] `Tools/BuiltIn/VisionTool.cs`：`read_image` 工具（`source` + 可选 `prompt`），未配置视觉模型时显式报错，不静默降级到主模型
- [x] `IFileSystem.ReadFileBytesAsync` 二进制读取
- [x] 装配：`AgentFactory.ConfigureServices` 调用 `AddBuiltInToolServices()` 注册容器服务，并按 `CliConfig.VisionModel` 条件注册 `VisionOptions`（Chat/Run 共享装配点）。教训：工具实例注册（`AddBuiltInTools`）与 DI 服务注册（`AddBuiltInToolServices`）是两条链，必须都接；此类装配缺口单测测不出，只能实弹暴露
- [x] `CliConfig.VisionModel` + `config` 向导视觉模型步骤 + CliStrings 双语资源
- [x] 单测 +30（协议线格式契约 / VisionService 分支 / VisionTool 行为），全量 598 通过
- [x] 实机验证：本地路径、sinaimg URL、中文 prompt 透传、未配置错误分支全部通过；glm-5.3-flash 实测接受图片输入

**V2 候选（待议）：**

- [x] 默认 prompt 中文化（2026-09-21：默认 prompt 改为中文并显式要求中文输出，`VisionTool` 内置默认值）
- [ ] HEIC/HEIF 支持（iPhone 默认格式，需先确认视觉端点支持）
- [ ] 发送前大图降采样（如长边 2048px，需引入 ImageSharp）

**明确不做：**

- `detail` 参数（`OpenAIImageUrl.Detail` 字段已预留，走 auto）
- 一次多图调用
- URL SSRF 防护（本地 CLI 场景风险低，与 web_fetch 口径一致）

---

### 24. 输出收尾管线与 WasTruncated 消费缺口（已闭环，2026-11-25 消费者落地）

**已实现（2026-10-03，环境变量 `INSIGHTA_OUTPUT_CONTINUATION=1` 启用，默认关闭）：**

- [x] `FinalizeTextResponseAsync` 统一收尾管线：截断续写（上限 16 轮）与空文本指令重试（`continue-after-empty.txt`）共享同一循环；草稿只存在于请求级投影，最终合并为一条助手消息，不消耗工具循环轮次
- [x] 统一 no-progress 止损：连续 2 轮无可见正文增量即放弃；空文本不是独立"重试"概念，归入 no-progress 判定
- [x] `AgentConfig.EnableOutputContinuation`（init，默认 false = 既有行为）；CLI 经 `INSIGHTA_OUTPUT_CONTINUATION` 环境变量接线（进程 env > CliConfig.Envs）
- [x] 开关关闭时空文本保持既有行为（continue / max-rounds 兜底）；止损收束仅开关打开时生效
- [x] 单测 6 项（续写收敛 / 耗尽标记 / 空文本恢复 / no-progress 止损 / 续写空转止损 / 开关关回归），全量 616 通过
- [x] 实机验证：researcher 子 Agent 空文本（thinking 截断）→ 指令重试 ×2 → 续写 ×2 → 收敛，全链路通过；历史无空消息污染，用量跨迭代累计正确
- [x] WasTruncated 语义 = **交付物完整性**：续写收敛后为 false，仅最终响应仍被截断时为 true；空文本止损不算截断（测试锁定）

**待处理：**

- [x] **消费者 ① 落地（2026-11-25）**：`EventRenderer` 在 TurnEnd 用量行后检查 `AgentResult.WasTruncated`，命中时渲染黄色 ⚠ 提示（`CliStrings.TurnTruncatedWarning` 双语："输出可能不完整：已达到模型输出上限，续写未能收敛"）。事件链零改动（`AgentTurnEndEvent.Result` 已携带该字段），纯渲染层消费
- [ ] 消费者 ② Telemetry `insighta.turn.truncated` 指标仍开放（候选与过程性字段评估维持原状）

### 25. Run 会话中断恢复：悬空 tool_call 的投影修补（分析定论，修复暂缓）

**风险面（已定论，2026-10-04）：**

- [ ] **触发条件**：run 进程在工具执行期被强杀/崩溃——`Agent.cs:616` 持久化回调逐条即时落盘 + AgentLoop 时序（assistant 先落盘 → 工具执行 → tool 结果后落盘），kill 落在窗口内则 messages.jsonl 停在 `assistant(ToolCallBlock)`
- [ ] **后果**：resume 时 `ToLlmMessage()` 无损转换，把无结果的 tool_call 发给 OpenAI → 400
- [ ] **排除场景**：进程活着 + 宿主不响应权限请求 → 超时 fail-closed Deny → denied 结果正常落盘，无悬空
- [ ] **修复方案**（已实现过一轮后按指示回滚）：`ChatSession.GetLlmHistoryAsync()` 投影层检测悬空 `ToolCallContent`，注入合成 `ToolResult`（`IsError=true`，文本"工具被中断"），复用 `ToLlmMessage()` 转换、存储不动、幂等；重写成本低
- [ ] **顺带发现**：AgentLoop 全文件零 `OperationCanceledException` 捕获、取消无收尾落盘（关联上方待办 5 / Hook 事件契约）；IPC 权限挂起不响应取消 token（`Task.WhenAny(pending, Task.Delay(timeout))` 未带外部 token）→ 优雅取消实际等权限超时 → Deny 落盘 → 下一轮循环开头抛 OCE，理论上无悬空（推论待实测）

关联：percho fork 阶段 0「中断恢复一致性」验收项（`architecture/percho-fork-design.md` §8）。

### 26. 工具权限授权的粒度与协议化（后续演进，2026-10-08）

**背景**：会话级权限持久化已完成（`IToolPermissionStore` / `permissions.json`，commit `d71205c`）。以下为调研中明确排除或暂缓的演进方向：

- [ ] **参数级授权**：当前粒度为工具名级（bash allowAlways = 会话内所有 bash 免审）。若要"只放行 `dotnet build`"需引入参数匹配规则（前缀/通配/精确），涉及注入防护与匹配语义设计，是独立量级的改动。Claude Code 的 permission rules 可作参考。
- [ ] **协议级预授权（原方案 C）**：`RunRequest` 增加 `PreApprovedTools`（CLI `--allow-tool <name>` 可重复），宿主启动 run 时显式传入预授权列表，Agent 创建时经与 `SeedAlwaysAllowedTools` 相同的注入点预填。适用于宿主自主持久化授权、不想依赖 CLI 会话目录的场景。与现有 `AllowedToolNames`（profile 收窄）形成对偶。
- [ ] **跨会话授权作用域**：当前授权严格限定单会话。若未来需要项目级/全局级（如 `~/.insighta/permissions.json` 或项目 `.insighta/`），需先解决授权证据的安全面（谁写入、如何审计、如何过期）。
- [x] **宿主侧过渡方案**：宿主可在 IPC 层自行记忆 allowAlways 决策并自动应答后续同名 request（协议不变，零 CLI 改动）；权限持久化落地后此方案仅作为宿主不依赖会话复用时的兜底。

### 27. Bash 执行超时配置化（暂缓，2026-10-14）

**背景**：`LocalShellExecutor` 默认 120s 超时为硬编码常量（commit `9a2e2dd`）。元培决定（2026-10-14）：暂不做配置化，维持现状。

- [ ] 若未来确有需要：经 `CliConfig` / `AgentConfig` → 构造函数注入传入；每次调用级 timeout 参数继续不暴露给模型——超时是宿主策略，不可被模型参数绕过。

### 28. config 命令 Application 化拆分（2026-10-15 工作目标）

**背景**：`ConfigReadWrite.cs` 恢复后千余行，混合参数绑定、语义校验、文件读写与呈现四层职责。与 Run / Chat 的 Command → Application 分层对齐（2026-10-14 与元培对齐）。

- [x] **第一刀只做 Command/Application 分层**：`ConfigCommand` 纯参数定义，`ConfigApplication`（实例类）接手全部逻辑，内部按 get/set、provider、model 分区或 partial，不再往下抽象；拆完仍觉得重再按 provider/model 拆类，别一步到位
- [x] **顺手收掉已知坑**：`Bind` helper 与「option 必须显式 `AddOption`」的 beta4 陷阱集中到一处；交互式 `TryResolveApiKey` 走注入的 `ISecretPrompter`，不再直接摸 `Console`
- [x] **验收**：`ConfigReadWriteTests` 125 项不改断言全绿；CLI 实测 `config get/set`、`provider set`、`model add/set/remove` 行为与现状一致（纯搬家 + 去静态，行为零变更）
- [x] **下游价值**：Percho P2.5 设置域消费 `config get/set --json` 契约，Application 化后桌面对接与维护成本更低

**完成记录（2026-10-15）**：

- 落地结构：`Apps/Config/ConfigApplication.cs`（sealed partial，非交互 get/set + provider/model CRUD + 投影）、`Apps/Config/ConfigApplication.Interactive.cs`（交互向导）、`Apps/Config/SecretPrompter.cs`（`ISecretPrompter` + `ConsoleSecretPrompter`）；`Commands/ConfigCommand.cs` 只剩参数定义 + `Bind` + `ExecAsync`；`Program.cs` 注册 `AddScoped<ConfigApplication>()`。
- beta4 陷阱（`SetHandler(handler, symbol)` 只绑定不注册）收口到 `ConfigCommand.Bind`；9 参数 `ModelSetAsync` 走 `InvocationContext` + `GetValueForOption`。
- 测试：`ConfigReadWriteTests` → `ConfigApplicationTests`（断言未动）全绿，全量 734/734；CLI 逐命令回归 27/27 PASS（get/set 错误分支、provider CRUD、model CRUD 含 9 参数路径、引用守卫、持久化落盘）。
- 附注：`Environment.SpecialFolder.UserProfile` 不吃 `USERPROFILE` 环境变量（Windows 从注册表 ProfileList 解析），进程级配置隔离只能备份/恢复 `~/.insighta/{config,models,auth}.json`。

---

### 29. Chat resume 不消费会话 thinking override（已完成，2026-11-08）

**背景**：run 协议已有完整 thinking 解析链（`--thinking` 覆盖 > `session.ModelOverrides.Primary.Thinking` > 全局 `model_defaults` → `options.ThinkingPreference`），且 `run.started` 已暴露生效档位（`provider` + `thinking` 字段）供 desktop UI 同步。但 ChatApplication 创建 Agent 时从未设置 `ThinkingPreference`——desktop 用 run 建的会话（如 `thinking=deep`），在终端 chat resume 时静默回落模型默认，两种入口行为不对称。

**完成记录：**

- [x] 启动/resume 路径（de4cdb2，2026-10-23）：`ExecuteAsync` 经 `ResolveChatThinking`（会话 override → 全局 `model_defaults`）填 `ThinkingPreference`
- [x] `/model` 切换路径（2026-11-08）：`HandleModelSwitchAsync` 重建 Agent 时补同一表达式 `ThinkingPreference = ResolveChatThinking(session, config)`。决策依据：落盘侧切换只改 `Primary.Model`、保留 `Thinking`，即持久化语义上档位存活，重建不消费则静默丢失；非 default 档位必须随切换覆盖，否则新模型应用不到当前推理强度。新模型不支持当前档位时按既有设计显式报错（不静默降级）
- [x] 验证（探针法，无需 TTY）：`sessions update --model deepseek/deepseek-v4-pro`（无能力目录条目，仅 default）+ 会话 `thinking=deep` → `run --session` resume 第一轮即报 `does not declare support for reasoning preference 'deep'`，证明切换落盘后档位被重建 Agent 消费；chat `/model` 与之共享同一解析表达式。CLI 测试 144/144

**顺带发现的 chat thinking 相关缺口：**

- [x] **welcome 显示 thinking 档位（已完成，2026-11-08）**：`ShowWelcome` 以 `Model: {model}/{thinking}` 格式展示合并后的最终生效档位（会话 override → 全局 `model_defaults`），default 也显式展示。实弹验证：无 override 会话显示 `glm-5.3/deep`（档位落全局层），会话 `--thinking fast` 显示 `glm-5.3-flash/fast`。
- [x] **chat 内 thinking 切换入口（已完成，a47504a，2026-11-11）**：`/model` 扩展为 `/model provider/modelId [thinking]`。三参时 `RunCommand.TryParseThinking` 解析档位，非 null（即非 default）档位在**切换前**经 `ModelReasoningResolver.Supports()` 预检能力目录 + 部署覆盖，不支持则报 `ChatThinkingUnsupportedFormat` 且不切换、不释放旧 Agent（不静默降级）。显式 `default` 等价清除会话 override 回落全局默认；省略参数沿用会话 override 链。落盘只写 `session.ModelOverrides.Primary.Thinking`，不触碰全局配置。同日 `/model` 无参列表改为按 provider 分组、组间无空行、当前模型绿色高亮 + `← current` 标记。**关键陷阱**：`TryParseThinking("default")` 返回 `(null, true)`，null 表示清除 override，不是 `ReasoningPreference.Default` 枚举值——早期实现按枚举判断导致 `.Value` 空引用崩溃。CLI 测试 144/144。
- [ ] **chat 非交互 unhandled crash**：chat 无非交互入口（run 才是协议化入口，属设计现状），但管道 stdin 下 `MultiLineTextPrompt` 抛异常一路冒到顶层 unhandled crash（`RunChatLoopAsync` 的 `PromptUser`），应捕获后友好退出。修复量级：小。2026-11-27 验证 T4 复现（`echo | insighta chat --permission-policy full_access` → exit 1 + 异常栈，已排除 `--permission-policy` 参数解析问题）。

### 30. `run` 非交互模式长 thinking 阶段静默中断（2026-10-23，复现 3/3）

**现象**：`insighta run`（含 `--profile` 与主 agent 两形态）在模型长 thinking 输出阶段进程静默退出——无 stderr、无 `run.failed` 事件、JSONL 事件流终止于 thinkingDelta/toolEnd。desktop 侧 reviewer 子代理审查任务连续 3 次中断（事件流 3100~4600 行、均在第 8 轮 thinking 附近），换 `mimo/mimo-v2.6-pro --thinking off` 后一次通过。

**线索**：
- `zhipu/glm-5.3-flash` 不支持 `--thinking off`（仅 default 档），长思考任务必触
- 中断点全部在 thinking 流式段，疑似流式管道/进程生命周期待查
- 复现命令：`insighta run --profile reviewer --task-file <md> --workdir <dir>`（reviewer 为全局 subagent）

- [ ] 排查 RunApplication/事件泵在长 thinking 流下的退出路径（无错误输出的静默 return）
- [ ] 验证 mimo 等模型 `--thinking default` 下是否同样中断（隔离 thinking 因素）
- [ ] 修复后补回归：长任务 + 高轮次（8+ 轮）run 不中断

---

### 31. 自我唤起：loop / 调度（能力愿望，2026-10-26）

**现状缺口：** 所有行动都必须由用户开口才开始。长周期任务（"两小时后查一眼构建"、"明早提醒 X"、"进程崩了告诉我"）接不住。

**与 shell loop 的区别：** `while true; do ... done` 跑在单次会话内，受命令超时和会话生命周期限制，不是解法。需要的是"多次唤起"而非"一直活着转圈"：

- [ ] 调度器在会话外面（宿主层面），到点重新拉起一次会话
- [ ] 每次唤起携带上下文（上次干了什么、该查什么），跑完即退出
- [ ] 发现要紧事才主动通知用户，否则静默

**衍生收益：** 记忆系统可被定期激活（如每天把最近项目动态与记忆对一遍，主动发现约定过期、坑重演），从被动抽屉变成活的账本。

### 32. 会话回溯：压缩之后还能找到源头（能力愿望，2026-10-26）

**核心诉求：** 从"结论 / 残片"回到"原始记录"的通路。记忆和压缩本身不是问题，问题是它们是单向的——信息只能被蒸馏进去，不能被溯源回来。有了这条回路，压缩可以更激进，因为丢细节的代价变小。

**两层问题：**

1. **会话内降级：** 长工具输出被压缩为预览 / 占位符 / 删除。源头通常还在（文件在磁盘、命令可重跑），但要防"不知道自己丢了什么"的处境——关键细节被降级而未察觉时，会拿着残缺信息继续推理。（与 #7 Tool Result Lifecycle v2 相关）
2. **跨会话失忆：** 过往会话的原始记录不可访问，只剩提炼后的结论。"当时到底怎么发生的"无从查证，只能靠用户回忆。

**形态设想：** 历史会话可检索（类日志翻查）；记忆里的每条结论能关联到出处。记忆管结论，回溯管证据。

### 33. 环境快照与一键回滚（能力愿望，2026-10-26）

**现状缺口：** 改代码前靠 git 或手动备份兜底，恢复成本不确定，导致重构 / 实验时偏保守。

**形态设想：** 动手前自动对环境（文件 + 依赖状态）打快照，失败一键 undo。与自我沙盒一体两面：一个让我敢跑，一个让我敢改。（与 Harness/Sandbox 规划相关）

**顺位靠后（未编号）：**
- 工具调用结果的持久缓存：大输出被降级后需要重跑命令，浪费且有时结果不可复现。
- 自我沙盒：可放心跑实验性脚本而不担心破坏用户环境。

---

### 34. Subagent 可观察闭环与权限补齐（2026-11-09 路线定稿）

**背景：** delegate 核心（静态预授权 + 独立子会话 + artifact 落盘 + 深度 1）已建成并实机验证，缺的是可观察性——数据全在，宿主看不见。调研依据见 `docs/references/percho-subagent-analysis.md`（Percho/Pi/pi-subagents/Codex/DSH 五方对照，15 节）；路线前身是 `percho-fork-design.md` §4 拍板（delegate 主路径 / run --profile 大门）。

**2026-11-16 更新：** 子代理审批透传 v1（run 侧）已落地，见 #41（da31aec）——S2 的权限语义有了"透传审批 + AllowAlways 自然持久化"的运行时基础；per-agent deny patterns 与拒绝原因枚举化未动。chat 侧透传的嵌套冲突分析（D5=b）见 `subagent-approval-policy-design.md` §6。

**2026-11-16 实时状态通道设计定稿：** desktop 交接文档 `InsightaAI.Agent.Desktop/docs/subagent-live-status-handoff.md`（§3 线上契约为唯一事实源，§4 主库实施步骤）。主库设计决策与交叉验证结论见 `agent-invocation-design.md`「实时状态通道与 Details 持久化」节。核心拍板：① 不加专用 SubagentProgressUpdatedEvent，走 ToolProgressUpdate.Details + 现有 AgentToolProgressEvent；② Details 挂 Message（非 ContentBlock），生命周期随消息，压缩丢弃/替代时随之销毁（三策略 with/原引用验证通过）；③ ToLlmMessage 读回 Message.Details 但不进 Content（resume+压缩一致性）；④ 序列化 WhenWritingNull + 显式 camelCase JsonPropertyName（存储通道无 policy）；⑤ 后期 Session 重设计为时间流（DSH 风格）是根治方向，本次不做。desktop 交叉验证发现 extractor artifactsDir/usage 形状不匹配（§5 重写范围，主库不动）。

**S1 桌面可观察闭环（最高优先，约 2-3 天）：**

**2026-11-12 双侧代码核查修正**（实证见 `percho-subagent-analysis.md` §13.1）：S1 实际是**两个独立缺口**——① 预览硬截 100 字符；② 无结构化字段。**2026-11-16 核实：两项均已关闭**（handoff §2.1 证据：`DelegateToolEndEventFrameTests` 断言 >100 字符；`AgentToolEndEvent.Details` + `ToolCallExecutor.cs:182` 透传；`CliSubagentDelegationHandler` 成功/失败两路组装 `SubagentToolResultDetails`；`BatchDelegateTool` 聚合各路 Details）。剩余缺口转入 S1-P2（实时态 + 落盘）。

- [x] CLI：`AgentToolEndEvent` 预览加宽（S1-1 已落地，`ToolResultProjection.EventPreviewLength` 可配，delegate 族 >100 字符，artifact 脚注可见）
- [x] CLI：委派结果结构化明细（`ToolResult.Details` = `SubagentToolResultDetails`，含 agent/task/model/usage/exitCode/error/sessionFile/childSessionId/artifactsDir/subagentType；遥测 `ToolResult.Metadata` = subagent.inputTokens/outputTokens/cacheHitTokens；batch 聚合两路均就位）
- [x] 事件透出：`AgentToolEndEvent.Details`（object?，UI-only）+ `Artifact`，执行器透传（AgentEvents.cs:146-164，ToolCallExecutor.cs:182）
- [x] desktop：event-mapper 补 `details` 契约透传 → `extractSubagentRuns` 检测 → SubagentRunCard 点亮（P1 终态已落地并合入 desktop master，元培 2026-11-19 确认真机回归）
- [x] 子会话只读检视（2026-11-11 拍板）：**Insighta 子会话复用现成 session replay**（childSessionId → messages.jsonl，零新工作）；**pi 子会话不做 desktop 回放**（私有格式，为其写第二套 replay 解析器投资比例不对；模型侧回查已由 SessionReference 脚注 + read_file 覆盖）。SubagentRunCard 上 pi run 仍显示 SessionReference 路径文本（可复制），仅无回放入口。实施注意：子会话是独立 session，会出现在 desktop sessions list——需加 Subagent 标记/分组，防主会话列表被污染（T2 顺带）。已结案：检视入口 + 分组过滤均落地（handoff §3.5，desktop master）

**S1-P2 实时状态 + 回放恢复（handoff §4，2026-11-16 设计定稿，d60002a 已落地）：**

- [x] 契约字段：`SubagentRunDetail` +Status(required)/Index(optional) + `SubagentRunStatus` 五态常量；全字段显式 `[JsonPropertyName]` camelCase；`TokenUsage` 显式命名（双通道同形）；BuildDetails 映射 done/failed/aborted；batch stamp Index
- [x] progress 结构化：`ToolProgressUpdate.Details`(object?)；`SubagentProgressUpdate` +SessionFile/ChildSessionId/Status；`ParentToolProgressReporter` 事实变化驱动（防洪泛）；`RedactDetails` 带 JsonStringEnumConverter(CamelCase)
- [x] 槽位快照发射器：`BatchProgressEmitter` 槽位数组（queued→running 闸门迁移→终态）+ lock 原子有序 + 取消路径 MarkAborted best-effort；单路桥接器 Started/终态发射；adapter 双路填充 session 事实
- [x] Details 落盘：`Message.Details` [JsonIgnore]（纵深防御）→ `MessageRecord.Details` 顶层（WhenWritingNull）→ messages.jsonl；AgentLoop 从 result.Result.Details 填入；ToLlmMessage 读回不进 Content；压缩 with/原引用自然保留。**冒烟修复**：落盘位置从 ToolResultContent 块内（永不触发）改为 MessageRecord 顶层（与 ToolResultState 同族）
- [x] 测试：隔离测试更新为新契约（落盘正向断言 + LLM 隔离保留）；9 项新增（两通道同形/round-trip/旧数据兼容/快照定序/enum 字符串/JsonIgnore/状态常量）；全量 777 绿（Agent 488 / Subagents 82 / Cli 207）
- [x] 实弹验收：delegate_batch 双路成功 + 失败路覆盖；progress 快照定序全量（queued→running→session 回填→done/failed）；end details 含 status/usage/childSessionId；messages.jsonl 顶层 details；其它工具 hasDetails=False；`smoke-review.jsonl` 保留供 desktop 对照
- [x] desktop（§5，另库另 PR）：event-mapper 补 details 透传 + agentToolProgress 映射；shared 契约吸收五态+index；reducer 认 delegate/delegate_batch + 全快照逐槽替换；回放消费落盘 details；extractor artifactsDir/usage 形状对齐。已落地（desktop 335ceb4 实时通道 + c16848b 数组优先，mapper 20/20 + subagent-details 23/23 + smoke-review.jsonl 371 帧回归；元培 2026-11-19 确认）

**S2 定义与权限补齐（约 2-3 天）：**

- [ ] per-agent deny patterns：`SubagentDefinition` 增加声明字段 → 映射子 Agent `DenyRules`（对齐 DSH"显式声明信任边界"哲学；Definition 只能收紧的既有原则不变）
- [ ] 权限拒绝原因枚举化：超时 / 断连 / 宿主崩溃三种 fail-closed 原因可区分（Telemetry 归因顺带受益）
- [ ] `insighta subagents` 命令面查漏补全（`ISubagentDefinitionStore` CRUD 契约已有）

**不做（明确边界，勿反复评估）：**

- 专用 `SubagentProgressUpdatedEvent`（2026-11-16 否决：走 ToolProgressUpdate.Details + 现有 AgentToolProgressEvent，理由见 agent-invocation-design.md §通道选择）
- message-board 式协作（Codex 在建方向，与深度 1 定位不符）
- 完整 activation 树 / FleetView 编排面板（等 L3 Orchestrator）
- background 委派变体（`run --profile` 协议在，真实场景出现再启用）
- OS 沙箱（远期）
- 五方对比反证：强制深度 1 正确——连 DSH 都需要 maxDepth 显式限深

---

### 35. todo 工具与桌面任务面板（2026-11-11 设计定稿 v2.6，路线 D+）

**设计依据：** `docs/architecture/todo-tool-design-review.md` v2.6（DSH 分层模型、五方源码对照、代码实证），本条为其 §5 T1 路线 D+ 版实施摘要。

**设计定案（推翻 2026-11-09 旧案"工具结果即态"，五路线对比与否决理由见评审文档 §3）：**

- 核心内置工具 `todo_write(todos)`，整表替换协议，`content + status(pending|in_progress|completed)` 三态；**不做 id / priority / activeForm / 依赖**；写入侧宽松条目上限（如 100 条拒绝）——activeForm 教训（Claude Code 模型产出两份同义文案）反向印证不加 UI 字段
- **权威存储 = `sessions/{id}/todos.json` 状态文件**：与 permissions.json / MEMORY.md 同族（原子替换、损坏/缺失回落"无清单"、无锁 last-writer-wins 与整表替换语义一致）；**不进 messages.jsonl**（语义纯净；回放不含清单是已接受的代价，审计靠 logs + messageId 锚点）
- **模型视图 = Layer 4 每轮注入**（D+）：`SystemPromptBuilder` 组装 `## Current Todo List` 节——空清单不注入；超过 `MaxItemsFullList=20` 条只列未完成 + 全量统计。Turn 内快照冻结、Turn 边界可能变化：压缩对抗彻底消失（MicroCompact 特判与 Anchored Summary 追加均不需要），cache 代价与 Memory 注入同构、可接受
- **实时 = `AgentTodosChangedEvent`**（不落盘，wire tag `agentTodosChanged` 供 run 协议透传，Todos 内联全量清单 + ToolCallId 锚点）；**不提供 get_todo 读取工具**（注入已覆盖；实弹若现查询需求再补）。status 线上格式为协议 snake_case（`in_progress`）——由 `TodoStatusJsonConverter` 在 run JSONL 序列化选项中**先于** `JsonStringEnumConverter(CamelCase)` 注册保证（列表内先注册者先认领；曾实测 camelCase `inProgress` 输出致 desktop extractTodos 静默丢 in_progress 行，`RunProtocolTests` 契约测试锁死）
- 工具 description 三约束（五方对照 §6.2）：恰好一个 in_progress（按 `ParallelToolExecution` 动态措辞）/ 调用后不在正文复述清单 / 仅用于 ≥3 步多步任务；2026-11-11 桌面验收实证"空清单冷启动无锚点、agent 不主动建清单"后扩为 **When to Use 主动性引导**（description 加邀请段 + core-instructions.txt 加 Task List Management 章节，见设计文档 v2.8 / §6.2 第 7 条）
- 子代理 Profile 默认排除工具并关闭注入

**T1 核心工具（约 2-2.5 天）：**

- [x] `Agent/Models/AgentEvents.cs`：`AgentTodosChangedEvent`（不落盘，Todos + ToolCallId，wire tag `agentTodosChanged`）——**实施修正**：事件名从 TodoUpdatedEvent 调整为 TodosChanged（对齐 agentContextUsageChanged 节奏）；锚点用 `ToolCallId` 替代 `MessageId`（tool message 由 executor 在工具返回后持久化，工具内拿不到消息 id，`MessageRecord.ToolCallId` 锚点语义相同）
- [x] 新增 `Agent/Abstractions/ToolEventEmitter.cs`：`IToolEventEmitter` 发射口——`ToolCallExecutor` 经 `ToolCallRequest.Events` 携带（progress 同款包装模式），`ToolExecutionContext.Events` 供工具 Emit（TryWrite fire-and-forget）；事件在 `todos.json` 落盘成功后才发出（事件 = 已确认的变更）
- [x] `Tools/BuiltIn/TodoTool.cs`：整表校验（trim/去重/未知字段拒绝——`ToolArgumentReader` 构造即拒绝 schema 外参数/条目上限 100）→ SaveAsync → Emit → 返回统计行
- [x] `Agent/Storage/ITodoStore.cs` + `SessionTodoStore`：原子写（临时文件 + `File.Move`），损坏/缺失回落"无清单"，参考 `SessionToolPermissionStore`；`TodoItem.Status` 字符串序列化（todos.json 由 desktop 直读）；状态文件基座抽留给 goal 落地时（第二遍复制先以共享 helper 形态观察）
- [x] 注入管线：`SystemPromptParams.TodoSnapshot` + `SystemPromptBuilder` Layer 4E + `TodoContextFormatter`（≤20 全列，>20 折叠 completed）；Turn 开始读快照一次、Turn 内复用（冻结语义 = prefix cache 缓解）；注入与 `todo_write` 注册联动（子代理排除工具后自动关闭）
- [x] 单测：协议校验（空白/未知 status/重复/超限/未知字段）、事件（成功后发射/失败不发射）、原子写、损坏回落、注入格式（全列表/截断/空清单/IncludeCompleted）

**T2 桌面接线（约 1 天，依赖 T1）：**

- [x] desktop `aware-backend.ts` getTodos：读 `todos.json`（回放/实时同源）——删 stub（2026-11-11，desktop `616d6a6`）
- [~] TodoPanel / LAN 卡片点亮——TodoPanel + agentTodosChanged 实时映射 + 显式空面板态已落地（desktop `616d6a6`，LAN projector/server 数据路径已通）；"从未写过"占位符态的呈现细节与 LAN 卡片视觉待 desktop 侧复核
- [x] CLI 不加面板：tool result 回显统计行 + 清单全文（v2.10 回显双通道语义）

**验收（2026-11-12）：**

- [x] 集成 round-trip：`AgentTodoRoundTripTests` 3 项（工具写入→落盘→事件→回显→resume 注入一致；从未写过不注入；**外部直写 todos.json→首轮可见**——desktop 直写路径的回归锁定）。全量 Agent.Tests 478/478
- [x] 实弹 `insighta run`（IPC 模式）：todo_write 审批→落盘→`agentTodosChanged` 帧→allowAlways 持久化→resume 0 审批，全链路通过；外加无历史会话外部写入判决测试（标记条目仅存在于 todos.json，模型准确报告——注入链路端到端实证）
- [x] 实弹 `insighta chat` 实调一次 todo_write（2026-11-12 元培人工交互执行，会话 6775489892e1）：审批提示弹出并 allowAlways（permissions.json 持久化 todo_write/whereami）、两次调用的 tool result 均回显清单、todos.json 落盘与状态流转正确（1 in_progress → 全 completed）；消息持久化无重复（12 行 / 3 tool，call id 各一次）。至此 #35 验收全部完成
- [x] D+ 专项：多轮 System Prompt 核对——临时探针实证 initial build 与 round rebuild 输出字节一致（52832，含 4 条清单节）；prefix cache 对照——两轮 turn `cacheHitTokens=25152/50461`（≈50%，Turn 内多轮重发命中），跨进程 resume `cacheHitTokens=0`（glm-5.3-flash 缓存不跨进程存活，D+ 收益只在 Turn 内兑现）

**实弹发现（2026-11-12）：**

- 默认 run 模式排除 todo 工具是 1a7346f 的有意决策（非交互形态安全默认）；todo 实时事件只在 IPC 模式可用，desktop 需走 IPC + 会话级 allowAlways
- 模型视图双通道竞争观察：当 tool result 回显（历史）与注入快照不一致时，glm-5.3-flash 倾向锚定历史回显（探针实证 prompt 已含新清单）。非缺陷——todos.json 是权威，desktop 不依赖模型复述；轻模型上的呈现滞后是可接受代价
- BOM 加固建议：PowerShell 5.1 `Set-Content -Encoding utf8` 写出的 UTF-8 BOM 会让 `SessionTodoStore.LoadAsync` 静默回落"从未写过"（损坏回落语义的副作用）；`SessionToolPermissionStore` 同族。建议读取前跳过 BOM（与 FileEditTool 换行规范化的既有先例同型）

**排期：** S1（先补 Metadata 双出口——`AgentToolEndEvent` 事件字段 + `MessageRecord` 落盘字段，见评审文档 §7.1.3）与 T1 无依赖可交错 → T2 → S2。落地后桌面任务面板 + subagent 基础设施全部对 Insighta 会话生效。

---

### 36. delegate_batch 并行委托（已完成，2026-11-09）

- [x] `Tools/BatchDelegateTool.cs`：1-10 路原子委托一次调用，每路独立子会话与独立结果；单路失败（如上游限流）不传染成功路，失败路可单独 `delegate` 补跑
- [x] `Tools/DelegationToolNames.cs`：委派族工具名的单一事实来源（Single/All），防子代理深度逃逸；reviewer 复核确认 `delegate` / `delegate_batch` 全覆盖、无散落硬编码
- [x] `ToolArgumentReader` 批量解析支持；chat / run 双宿主接线
- [x] 实测：3 路并行启动间隔 ~6ms，总耗时 ≈ 最慢单任务（2.9× 收益）；限流部分失败的容错语义验证（4 并发挂 3 → 3 并发挂 1 → 单跑全过 → 混合编组 4 并发全过，结论：上游是滚动速率窗口而非固定并发上限）
- [x] `BatchDelegateToolTests`（stub 进程驱动，265 行）；已合入 `research/desktop-ui`（d57b0db）

### 37. pi 外部子代理——派发形态（已完成，2026-11-09，范围拍板）

**动机：** 指挥 codex / claude code 缺乏正经 CLI 协议；Pi（piagent.fyi）的 `--mode json` / `--mode rpc` 提供文档化的宿主驱动契约，以它练手外部子代理。**范围拍板（元培）：只做派发任务（json 模式单次委托）；RPC 长驻多回合 / steer / followUp 明确不做。**

- [x] 单一 `delegate` 入口按 AdapterKey 路由：`PiSubagentDefinition` + `CliPiSubagentAdapter`（spawn `pi --mode json`，消费事件流至 `agent_settled`），`SubagentDispatcher` 零改动
- [x] storage 路径接口：`IMessageStorage.GetSessionDirectory(sessionId)` 默认 null / `JsonlMessageStorage` 实现——两个 adapter 的会话路径全部从 storage 派生，磁盘布局成为 storage 私有细节（pi review 指出的硬编码重复就此解决）
- [x] `SubagentInvocationResult.SessionId`（裸 UUID，按 pi 文件名 `{timestamp}_{id}.jsonl` 以 `Guid.TryParse` 解析）与 `SessionReference`（可打开的绝对路径）分离；脚注 `[subagent session: <path>]` 供主 Agent 回查 pi 原始历史
- [x] 安全决策（已记录）：pi 会话 JSONL 绕过 `ToolResultProcessor` 脱敏管道，pi 读过的内容原样落盘；`invocationId` / `parentSessionId` 路径段白名单（ASCII 字母数字 + 连字符，拒绝 Windows 保留设备名 CON/PRN/AUX/NUL/COM#/LPT#）
- [x] pi-coder 定义（`~/.insighta/subagents/pi-coder/`）：模型走智谱 Anthropic 兼容端点（`api: anthropic-messages`，与主代理同模型池）
- [x] 混合编组实弹（2 Insighta + 2 pi 一次 delegate_batch）：4 路全过；两套引擎独立统计 .cs 文件数交叉吻合（240→244 差值恰为 pi 合并新增文件）；pi 的 git log 看到主仓库合并提交（工作目录继承宿主）；两个 pi 进程启动差 7ms
- [x] pi 交叉 review：判定四个核心文件跨平台无 blocker（`UseShellExecute=false` + 显式 node 路径、`OperatingSystem.IsWindows()` guard、全程 `Path.Combine`）；采纳两条修复（`ExtractSessionId` GUID 守卫、保留设备名拒绝）
- [ ] 遗留小项（低优先）：working directory 配置化（`PiSubagentDefinition` 决策留后续迭代）、`PiProcessResolver` 的 node 解析打磨
- [ ] pi 超时路径真机验证（低优先）：`CliPiSubagentAdapter` 超时分支已杀一次进程（:137），`finally` 里 `KillAsync` 二次调用（:144）有 `HasExited` 判空安全；但超时后 `FinishFailedAsync` 内 `await stderrTask` 遇孙进程（Node 子进程）持有管道时可能拖住——逻辑正确、注释已意识到，需真机跑一次超时中断确认不挂死。

**成本可观察（2026-11-10 修正）：** 全天账单对照（20261109 全家族日志 7 个文件，115 Turn，总计 51.3M tokens ≈ 元培账单口径）推翻了初版"82% 黑账"的判断——初版只统计了基础名日志文件、漏掉大小滚动的 `_001`~`_006` 系列。真实构成：**主会话自身占 74%（38M，长对话上下文重发）**，其余 19 个子代理会话合计仅 ~130 万（2.5%，delegate 的独立会话 + artifact 外置成本隔离有效）。**"子代理日志接线排查"为误报撤销**——子代理日志一直在滚动文件系列里正常记录。

- [x] `SubagentInvocationResult.Usage`（`TokenUsage?`，与 LLM 层同型）：Insighta 侧透传 `AgentResult.Usage`；pi 侧从 json 模式事件流 assistant `message_end` 的 usage 累计（pi 已归一化为 input/output/cacheRead/cacheWrite，映射进三个共享字段）；委派 handler 填 `ToolResult.Metadata`（`subagent.inputTokens` 等三键）供 telemetry 消费。智谱 Anthropic 兼容端点的 prompt cache 实测可用（`cacheRead` 非零）
- [ ] pi 成本优化（低优先）：轻量任务的 system prompt 注入裁剪（单轮实测 input 20221——AGENTS.md + 全部 skills 注入对轻任务偏重）；长任务可享 prompt cache
- [ ] 主会话上下文成本（新认知）：真正的 token 大头是长会话每轮的上下文重发，压缩阈值与 Preview 长度的既有机制价值得到对账验证；可评估更激进的工具结果投影策略
- **教训：** 消费 pi 事件流必须读到自然结束，管道早闭（如 PowerShell `Select-Object -First 1` 掐死 stdout）会导致 pi 会话不落盘
- 已合入 `research/desktop-ui`（merge ec16181）

---

### 38. sessions delete 文件锁未处理崩溃（已完成，2026-11-25 修复落地）

- 现象：`insighta sessions delete` 撞上瞬时文件占用（常驻 insighta 进程持 `sessions.jsonl` 句柄）时，`JsonlMessageStorage.WriteAllSessions` 的 MoveFile 抛 `UnauthorizedAccessException`，未处理一路冒到 CLI 顶层（裸栈 + exit 1）。`DeleteSessionAsync` 的注释其实预期了该场景（"关闭占用方后重试即可"），但命令层没有兜底；实测重试即成功，非永久性失败。
- [x] 修复落地（2026-11-25）：`SessionsCommand` 单删捕获存储层占用异常 → `SessionsDeleteFileLockedFormat` 双语提示（会话保持注册，return 1）；批删逐会话容错——成功的照删、锁定的保留且**项目注册不解除**（避免孤儿会话），部分失败逐条汇报（`SessionsDeletePartialFailureFormat`）。测试 2 条（持 FileStream 模拟真实锁），SessionsCommandTests 42/42 绿

---

### 48. 写文件统一化：AtomicFile / JsonStateFile（2026-11-25，Phase 1+2 完成）

- 起因：同一"tmp + Move(REPLACE_EXISTING) + finally 清理"模式被手抄三份且质量参差——`JsonlMessageStorage.WriteAllSessions`（FileIoRetry 包裹）、`SessionTodoStore`（1 次固定 50ms）、`SessionToolPermissionStore`（**无重试**）。正确轮子早已存在（`FileIoRetry`，FileMutex.cs，5 次指数退避、异常集含 UnauthorizedAccessException），但 `internal` 可见性把 CLI 挡在门外，是重复的根因。
- Phase 1（core 原语）：`Storage/AtomicFile.cs`（public）——`Replace`/`ReplaceAsync`（tmp 带 GUID、FileIoRetry 包裹的 Move、finally 清理、`retry:false` 供外层已有重试的调用方防嵌套放大）、`ReplaceTextAsync`（UTF-8 无 BOM）、`ReadAllBytesSafe`（缺失→null + BOM 剥离）；`JsonStateFile.TryReadAsync/WriteAsync` 糖衣（缺失/损坏/BOM/瞬时冲突→default，`[JsonRequired]` 继续生效）。`FileIoRetry` 保持 internal。
- Phase 2（四处迁移）：SessionTodoStore（白得 5 次退避，替换手写重试）、SessionToolPermissionStore（**白得重试，修掉真实缺口**——desktop 直读窗口此前直接写失败）、SessionMemoryHook（MEMORY.md/`metadata.json` 走原子替换，metadata 损坏从"反序列化抛异常打挂 hook"变自动重建）、`JsonlMessageStorage.WriteAllSessions`（重试层收敛进 AtomicFile）。**语义不动**：各 store DTO、`[JsonRequired]`、损坏→默认的业务语义（todo"从未写过" vs permission"未授权"）。messages.jsonl 追加与 SQLite memory 不属此类，保持原状。
- 测试：AtomicFileTests 7 项（BOM/缺失/重试下界断言 ≥300ms 证明 5 次退避/临时文件清理/文本往返/JSON 往返）；Agent.Tests 566 / Cli.Tests 247 全绿。
- **pi-coder 交叉 review（2026-11-26）**：无 H 级；4 M 已修（M1 SessionsCommand 删除路径 catch 扩宽 IOException/UnauthorizedAccessException——#38 原始故障源 sessions.jsonl 索引重写在 AtomicFile 重试耗尽后裸抛，批删循环会被非 IOE 异常中断；M2 ReplaceAsync 死语句 `File.Exists(tempFile);` 删除；M3 JsonStateFile.TryReadAsync 的 ReadAllBytesSafe 移入 try，契约"瞬时冲突→default"与行为一致；M4 finally 的 tmp 清理加 try/catch，清理失败不得吞 Move 原始异常）；L1 测试断言收紧 ≥45ms→≥300ms（FileIoRetry 实际退避 375ms，原断言 2 次尝试即可满足）。L2 重试内 Thread.Sleep 不可取消（375ms 有界，接受）；L3 `retry:false` 当前零调用方（防御性 API 保留）。
- 遗留（范围外留档）：`CliConfig` 的 config.json / models.json 保存仍是裸 `WriteAllText`（低频但同族），迁移到 AtomicFile 是候选后续。**pi 复核另发现 5 处手搓 tmp+Move 同族实现未迁移**：`LocalFileSystem.cs:73`、`JsonMcpServerProvider.cs:68`、`SkillStateStore.cs:85`、`LocalSubagentCatalog.cs:209`、`ProjectStore.cs:247`。memory metadata 自动重建会丢原 CreatedAt（当前零消费方，若未来有人消费需改重建语义）。

---

### 39. Anthropic 端点推理强度旋钮的协议形状分裂（2026-11-13，备忘）

- 背景：千问 AI 平台同一模型在不同协议下强度字段位置不同——OpenAI Chat Completions 用顶层 `reasoning_effort`，Anthropic Messages 用 `output_config.effort`，且 `thinking.budget_tokens` 已标注**即将废弃**（新接入建议 effort）。
- 现状：`AnthropicAdapter` 的 Effort 分支发 `thinking:{type:"enabled"}` + **顶层 `reasoning_effort`**（当初为智谱 GLM-5.3 端点实测验证的形状），仓库内无 `output_config` 支持。本机 `qwen` provider 正是 `adapter=anthropic`（`token-plan.maas.qianwenaiapi.com/apps/anthropic`），所以 qwen 系列目前拿不到强度档位。
- 已落地（方案 A，纯数据）：能力目录新增 `anthropic/qwen4-max-preview`、`anthropic/qwen3.8-max`、`anthropic/qwen3.8-flash`，`strategy: none` + `supported: [default, off]` + `off → thinkingDisabled`。依据：三者均混合思考模式、默认开启，可 `thinking:{type:"disabled"}` 关闭。`glm-5.3` / `glm-5.3-flash` 现有 `low/high/max` 且无 off 的映射与文档一致，未改动。
- 验证（2026-11-13）：JSON 只读校验通过（15 条，三条 `anthropic/qwen*` 形状正确）；CLI 项目构建 0 警告 0 错误，asset 已复制到 `bin`；逐条比对 `ModelReasoningResolver.Validate` 规则均满足（`strategy: none` 只映射 off、anthropic 仅接受 `thinkingDisabled`）。**未做**：全量测试（`Cli.Tests` 被并行 AgentFactory 重构遗留的 `CliAgentRuntimeTests.cs:24` CS7036 阻塞，与本次改动无关；`LLM.Tests` 按元培指示中止）、`--thinking off` 端到端实弹。元培实机反馈千问模型运行正常。
- [ ] 方案 B：给 `AnthropicAdapter` 增加 `output_config.effort` 形状，并与智谱顶层 `reasoning_effort` 区分（capability 加 wire 标记或按 provider 判定；**不得按模型名推断**，违反既定设计）。映射建议 `fast→low`、`balance→medium`、`deep→xhigh`；`fast` 不能用 `minimal`（Anthropic 侧枚举只有 `high/max/low/medium/xhigh`），`max`/`high` 平台会映射为 `xhigh`。
- [ ] 可选前置探针：对 `qwen3.8-flash` 实弹发顶层 `reasoning_effort`，确认端点是否两种形状都收；若收则 B 可省一次适配器改造。
- 关联：开启思考时平台要求 `max_tokens > thinking.budget_tokens`（这三个模型的 `max_tokens` 含思维链），与 #21 的 budget / max_tokens 协调属同一类问题。
- 文档来源：[thinking 指南](https://platform.qianwenai.com/docs/developer-guides/text-generation/thinking)、[Anthropic Messages API 参考](https://platform.qianwenai.com/docs/api-reference/chat/anthropic)

---

### 40. 根命令 --help 应展示全部子命令（2026-11-13 反馈）

- 现象：`insighta --help` 目前显示的是 chat 命令的帮助（chat 被当作根命令的默认形态），run / sessions / config / mcp / skills / subagents / projects 等顶层子命令不可见，命令面可发现性差。
- 期望：根帮助列出全部顶层子命令（chat / run / sessions / config / mcp / skills / subagents / projects…），各命令详细帮助收敛到 `insighta <command> --help`。
- [x] 根因：`Program.cs` 里「首参以 `-` 开头自动补 chat 子命令」的隐式改写把根级选项（`--help`/`-h`/`--version`）一并劫持给 chat。修复（2026-11-18）：整段改写逻辑删除（元培拍板——多入口时代不再默认 `-c`，从 Claude Code 继承的习惯只保留「无参直进 chat」）；根 help 走 System.CommandLine 默认渲染，8 个顶层子命令全部可见。
- [x] 决策点：无参直进 chat 保留（独立分支，不走 InvokeAsync）；`insighta -c` 不再等价 `insighta chat -c`，`-c/--continue` 只在 chat 线内生效，未知根选项报错并提示 `-h`；desktop 全部使用完整命令，不受影响。Cli.Tests 210/210；根 help / chat --help / --version / `-c` 拒绝路径实测通过。

---

### 41. Subagent 审批透传（SubagentApprovalPolicy）— v1 run 侧已完成（2026-11-16）

**设计与决策：** `docs/architecture/subagent-approval-policy-design.md`（D1-D7 全拍板）。第三阶段 ③，承接 ① 正向投影（55ca548）与 ② adapter 单例化（2e43b62）；提交 da31aec（含 sequence 修复）。

- [x] core 枚举 `SubagentApprovalPolicy`（Silent/Passthrough，Subagents 包）；config 继承 `CliConfig.subagent_approval`（D2 修订：无 run flag——子代理治理是内部控制策略；与 PermissionPolicy 不同，只能从 Silent 基线收紧，无静默放宽方向）
- [x] IPC source 感知面：`permission.request`/`ask.request` 可选 `source`（subagent:<definitionId>）+ `invocationId`；主代理帧字节级不变；`IpcPermissionHook.RequestAsync` 提取、`IpcAskChannel` 重载保方法组兼容
- [x] `ISubagentInteractionChannel` + `StdioSubagentChannel`（共享父 IPC 实例，id 路由 / CancelAll / stdin reader 零改动）+ `SubagentPassthroughHook`（adapter 创建后注入，AgentFactory 零改动）
- [x] `CliHostTemplate` 通道位 + `AttachDelegationTools` 可选参 + RunApplication 时序重排（ipcHook 创建上移）
- [x] adapter：ask_user 双形态（透传 / no-op）、无通道降级 Silent + stderr Warning（D5=b：chat v1 不建终端通道）
- [x] AllowAlways 自然落子会话 permissions.json（D6，复用现有基础设施）；D7：run.started 不加 subagentApproval 字段
- [x] sequence 竞态修复（desktop E2E 中 explorer 子代理发现）：帧序号分配从 CreateEnvelope（锁外）移入 WriteAsync 写锁，占位保 wire 字段序；RunJsonlWriterTests 2 项（64 路并发流程序号单调无空洞）
- [x] 验证：14 项新测试；Cli 207 / Subagents 82 / Orchestrator 51 / Agent 479 全绿；三轮实弹全过——CLI run IPC（标记帧/路由）、desktop 单子代理（弹窗 + AllowAlways 落盘）、desktop delegate_batch 并行（33.6μs 双启动、三份授权隔离、二次 read_file 0s 短路）

**后续（详见设计文档 §6/§9/§10）：**
- [ ] run 级自动化集成测试：把实弹路径锁进 RunProtocolTests 防回归
- [ ] chat 侧 Passthrough（D5=b 后续）：先补既有串行 + Live + SelectionPrompt 组合实机回归 → Live 暂停机制 + 全局提示锁 + TerminalSubagentChannel + chat flag；嵌套冲突分析见设计文档 §6
- [ ] config 命令面：subagent_approval get/set 白名单 + CliStrings 双语资源 + ConfigJsonItem 投影（元培手动；当前直编 config.json 已可用）
- [x] desktop：source 身份展示（弹窗/卡片显示子代理来源；帧已带字段，旧 desktop 忽略未知字段向后兼容）。已落地（desktop `feat/permission-source-display` 5fb19cf）：shared `parseSubagentSource` + bridge/lan-server 透传 + ApprovalDock/AskDock/lan-web 两卡来源展示。拍板（元培）：显示规范化不做身份统一——具名显 definitionId、ad-hoc 类别化「临时子代理」、`subagent:` 前缀与内部 id 不进 UI、invocationId 仅透传预留。pi-coder review 一轮（S1：LAN server ask 重建漏传已修，其余 nits 记录取舍）。验证：typecheck 三 workspace 绿、desktop 750/750、backend 全量零新增失败；实弹 PC 具名/ad-hoc + LAN 子代理弹窗元培真机全过

---

### 42. Session 目录外部注入（测试隔离，2026-11-18 备忘）

- 动机：测试/自动化产生的会话混入 `~/.insighta/sessions` 主目录，污染真实会话列表与记忆底座。pi 支持变更 session 目录，insighta 缺同等的注入点。
- 期望：支持外部注入 session 根目录——测试时注入环境变量即可整体隔离，像 pi 一样可重定向。
- [ ] 勘察会话根路径消费点：`JsonlMessageStorage` 基路径及 `SessionDirectory` 派生资源（memories、tool_results、permissions.json、todos.json、pi-sessions）
- [ ] 定注入形态：环境变量优先（测试注入最轻，如 `INSIGHTA_SESSIONS_DIR`），评估 CLI flag / CliConfig 是否需要；明确与其他 `INSIGHTA_*` 目录类变量的关系
- [ ] 回归：注入后 `sessions list` / resume / 会话级资源整体落位，主目录零写入

### 43. Subagent 异步化与会话间唤醒机制（研究，2026-11-18 备忘）

- 动机：delegate 当前同步阻塞，主对话在子代理完成前不能继续；长任务（调研、批量评审）期望「发起即返回，完成后唤醒主对话继续」。
- 背景：percho-subagent-analysis 曾把 background 委派变体列入不做清单（`run --profile` 协议在、按需启用），本条目重启该方向；#34 S1 的实时状态通道（`SubagentRunDetail`）异步化后天然成为进度查询入口。
- [ ] 调研委派形态：后台变体（fire-and-forget 发起 + invocationId 句柄）vs 宿主轮询 vs 完成事件回流父会话
- [ ] 唤醒机制：主会话空闲时注入子代理完成通知/摘要（基于会话间通信；参考已有跨会话协作与 session wakeup 调研，commit 7f77a76）
- [ ] 语义边界：主对话结束后未完成子代理的收束；同一子会话被多次唤醒读取的幂等性；与 `run --profile` 协议、#34 状态通道的职责划分

### 44. Orchestrator 动态 Subagent（调研完成，待排期，2026-11-18）

- 动机：DAG 节点目前只能按 `AgentId` 引用 Team 预定义成员；目标是「规划器输出 DAG，每个节点是临时定义的 subagent」。`SubagentDefinition` 的 source-neutral 注释（"A catalog may persist it, while a DAG may provide one inline"）已预留内联形态。
- 调研结论（10 框架，见 `references/dynamic-subagent-designs.md`）：主流共识「LLM 只路由不创建」；唯一官方实现是 CAMEL Workforce 的 `WorkerConf`（description/role/sys_msg 三字段，coordinator LLM 结构化输出 → clone 模板实例化），触发于失败恢复 `CREATE_WORKER` 而非主规划路径。能力边界全部是创建时静态白名单；replan 主流语义是改计划不是改图。「每节点全新 spec」无主流完整闭环先例，安全边界需自立。
- [ ] 档 1：模板 + 覆盖（clone 语义）——AgentNode 支持引用预定义 base + 覆盖 instructions/工具子集/model；现有 SystemPrompt/ToolNames 覆盖是半成品起点
- [ ] 档 2：Send 式 fan-out——同一 spec × N 份并行实例（map-reduce），与动态规格正交的轴；DAGScheduler 支持节点多实例
- [ ] 档 3：全内联规格——TaskPlanner 输出 per-node 小 schema（参照 WorkerConf），实例化前校验（工具 ⊆ 宿主池走正向投影、model 引用有效）；临时定义随 DAG plan 落盘不进 catalog，用户主动转正才持久化
- [ ] 失败恢复策略集评估：RETRY / REPLAN / REASSIGN / DECOMPOSE / CREATE_WORKER（CAMEL 五级）作为 Orchestrator 词汇表；CREATE_WORKER = 运行时增节点的可行性参照
- 安全约束：动态 spec 只能收紧不能放宽宿主能力；SecurityPolicyHook 无条件；深度限 1 结构性保证不变

### 45. BashTool 内建危险命令过滤误伤 `-Format`（2026-11-24 已修复）

- 现象：并发控制实验（5 个 ad-hoc 子代理带时间戳任务）中，`Get-Date -Format o` 全部被拒，错误消息 "This command is blocked for safety reasons..."；实测复现——bash 里 Python 脚本的字符串字面量含 `-Format` 同样中招。
- 根因：`BashTool.IsDangerousCommand` 硬编码关键字表用**子串 Contains 匹配**，`"format "`（带尾空格）命中一切含 `format ` 的命令；本意只拦 Windows `format c:` 磁盘格式化。
- 修复（声明式规则引擎重写）：子串匹配 → `DangerousRule` record + `CommandRule` 工厂（首词锚定 + required flags + 目标谓词三要素），11 条规则带名字。修掉既有误伤（`format`/`rm -rf /`/`chmod -R 777 /`/`del|rd /s /q c:\` 改边界锚定），`dd if=` 重写为 `of=` 写块设备（豁免 `/dev/null`）；PowerShell 补齐：`Remove-Item` 族别名感知打根/家目录/自引用、`Format-Volume`、`Clear-Disk`、`irm|iex` 拉取执行，`-WhatIf` dry-run 豁免。拦截消息带命中规则名 + deny_list 指引。
- 设计原则：底线集准入 = 误伤率≈0 且漏拦代价灾难性；有合法工作流的策略性规则（`.git` 删除、`Set-ExecutionPolicy`、force push 等）走 deny_list 不进内建表。已知局限（token 切分不解析引号/管道、`powershell -Command` 嵌套不展开）写入代码注释。
- 测试：首轮新增 39 项；2026-11-25 reviewer 加固轮修复 H1 链式命令绕过 / H2 通配符盘根 / H3 父目录逃逸 / M1 dd 引号与物理盘 / M2 mkfs 前缀 / M3 OR 语义，守卫用例累计 63 项（40 拦截 + 22 放行 + 1 错误标注），BashTool 定向 70/70；全量 Agent.Tests 559/559。deny_list `dd if=*` → `dd of=*` 语义对齐。
- [x] 修正匹配语义并补测试
- [x] 拦截错误消息附上命中的规则名
- [x] CLI 更新后实弹验证拦截生效（2026-11-24，workbuddy/auto 驱动 31 例：拦截面 21 例全 PASS——均落在模型拒绝层，模型安全对齐先行拦截、内建过滤器定位为最后防线；放行面 9 PASS + 1 边界（dd 纯读模型也拒，方向更严不算误伤）。结果与工程发现（批量 spawn >4 子进程挂死）已回填 agent-security-design.md §10）

### 46. .NET 9 → .NET 10 LTS 升级（2026-11-19 调研完成，待拍板）

- 背景：.NET 8/9 已于 2026-11-10 终止支持；仓库 16 个 csproj 全 `net9.0`，无 global.json，本机默认 SDK 已是 10.0.403。混编调研（researcher 联网 + ad-hoc 本地盘点 + pi-coder 交叉验证）结论：阻力小，预计 0.5–1 人日。
- 两引擎交叉验证吻合：无条件编译符号、无不支持 net10.0 的包；包版本混用（`Microsoft.Extensions.Hosting`/`System.Text.Json` 9.0.0 与其余 10.x）升级时顺手拉齐。
- **唯一"漏掉必坏"点**：`InsightaAI.Agent.Cli.csproj` 2 处硬编码 `tools\net9.0\any\` PackagePath（打包资产路径，字符串写死、编译不报错，漏改则资产进孤立目录运行时找不到）。
- 其他改动点：3 个验证脚本硬编码 `net9.0` 输出路径（`tools/stage0-ipc-*.ps1`、`tools/verify-permission-persist.ps1`）；新增 global.json 钉 SDK；LLM 项目显式 STJ 9.0.0 引用移除或升 10.x。
- 官方 breaking changes 重点关注：`ActivitySource` 行为变更（项目有 Diagnostics/OTel）、`System.Linq.Async` 收编核心库的潜在命名冲突；CLI 侧留意 `dotnet new sln` 默认 `.slnx`、无版本 PackageReference 报错、restore 默认审计传递依赖。
- 策略：TFM 升级与 System.CommandLine/xunit 大版本升级分开做；验证网现成（全量测试 + chat/run IPC 实弹脚本）。
- [ ] 拍板升级窗口
- [ ] 分支执行：16 csproj + PackagePath + 脚本路径 → restore 看告警 → 全量测试 + IPC 实弹冒烟

---
### 47. SessionTodoStore review 遗留发现（2026-11-19 reviewer 审查）

- 缺 `todos` 属性 ≠ 损坏：`TodoFileState.Todos` 默认 `[]`，`{"version":1}` 这类缺属性的合法 JSON 反序列化为空清单，落入"显式清空"分支而非"从未写过"——与读取处注释声明不符；desktop 两种态展示不同（占位符态 vs 空面板态）。修法候选：`Todos` 加 `[JsonRequired]`，或 nullable 判空区分缺失与显式空。
- `SaveAsync` 的 `File.Move` 阶段 `IOException` 无捕获：并发读者持有读句柄期间 replace 失败 → 整次 `todo_write` 报错（desktop 直读窗口撞上写入时偶发）。建议重试一次或捕获后降级处理。
- 进程强杀残留 GUID 临时文件（finally 不执行）——已知取舍，与 `SessionToolPermissionStore` 同族，可接受，仅备忘。
- [x] 修复落地（2026-11-25）：① `Todos` 加 `[JsonRequired]`——`{"version":1}` 回落"从未写过"（占位符态），`{"todos":[]}` 保持显式清空（空面板态）；② Move 失败重试——**实弹发现 FileShare.Read 读者阻塞 replace 抛 `UnauthorizedAccessException` 而非 IOException**，初版 catch 漏掉该分支已修；③ BOM 剥离同步落地（ReadAllBytes + 前缀剥离）。测试 4 条新增（含确定性重试断言：锁死目标断言耗时 ≥45ms 证明重试发生，不玩时序竞争），SessionTodoStoreTests 9/9 绿。**后续已统一迁移到 AtomicFile/JsonStateFile，见 #48**（此条目保留作决策记录）
- 修复时机：与 #35 BOM 读取加固同文件（`src/InsightaAI.Agent.Cli/Services/SessionTodoStore.cs`），修 BOM 时顺带处理最省。
- [ ] BOM 加固落地时一并处理缺属性语义与 Move 兜底

---

### 49. chat 交互模式 ask_user 卡住（已完成，2026-11-27 串行 clamp 修复 + 实弹验收闭环）

**现象**：`insighta chat`（命令行交互模式）会话中 `ask_user` 卡住；同会话后续又出现整个 CLI 无响应。

**闭环（2026-11-27）**：根因为「交互 + Default 下并行工具执行」——模型单轮并发发多个 gated 工具时，两个 `SelectionPrompt` 无互斥抢终端（`ToolPermissionHook` 全文件无锁，glm-5.3-flash 实测会这么发），与 2026-08-21 串行消费边界记录同族。修复 = agentfactory-kernel 重构的串行 clamp：`ShouldSerializeTools(isInteractive, policy)` 纯函数 + 工厂内条件 clamp（交互 + Default 强制 `ParallelToolExecution = false`，其余象限不触碰配置值）。元培实弹验收通过：ask_user 两次实弹 + 审批链路 + permissions.json alwaysAllowed 免弹窗直通 + 拒绝路径全 PASS（其中一项为 D5=b 预期内未实现非回归）。`AgentFactoryJudgmentMatrixTests` 锁定四象限。

**现场线索**（会话 `8017191d5c7c`，2026-11-27）：

- 同一会话内 ask_user 曾成功返回一次（用户选择了选项），说明并非必现的入口性故障；
- 会话最后一条消息（idx 43）是 bash 调用执行 `echo "..." | dotnet run -- run --task - --permission-mode ipc`，**无工具结果落盘、会话戛然而止**——bash 120s 超时兜底未生效或整个 CLI 已被拖死；
- 此前 chat 会话中模型用 bash 跑长驻 IPC run 子进程是模式外用法（IPC run 在 stdin 管道上同步阻塞等待权限应答）。

**候选根因**（调查起点，非结论）：

1. Spectre `Live`（ToolProgressWindow）与 `SelectionPrompt`（ask_user / 权限审批）的终端所有权冲突——2026-08-21 串行消费边界记录的同族风险；审批透传 D5 决策明确「既有串行+Live 组合未完成实机回归」；
2. IPC run 子进程 stdin 阻塞传导：Default 策略的 `RunApplication` 在 IPC stdin 管道上同步阻塞等待应答，bash 工具等待进程退出 → 超时 Kill → 排空管道路径若也卡住则整个 CLI 失去响应；
3. 权限审批 UI（bash 首次执行）与工具进度 Live 的嵌套冲突。

**待办**：先复现最小用例区分「ask_user UI 自身卡住」vs「bash 子进程拖死 CLI」→ 按根因走 D5 方案（Live 暂停 + 全局提示锁）或 bash 子进程 stdin/stdout 隔离加固。

### 50. 移除 `IsInteractiveSession` 装配参数（方向备忘，2026-11-27）

**背景**：agentfactory-kernel 重构（refactor/agentfactory-kernel 分支）后，`AgentCreationOptions.IsInteractiveSession`（原名 `EnableInteractiveToolPermission`）职责收窄为单一语义：告诉 AgentFactory「这个会话有没有交互终端在环」，驱动工具执行的串行/并行派生——交互 + Default 强制串行（TODO #49 根因修复），非交互强制并行（run IPC id 键控并发安全、子代理无 UI）。

**问题**：它本质是「通道能力」被压缩成一个 bool 塞在装配参数里，且默认值 true（chat 形状）要求 run 三个构造点 + subagent adapter 记得显式传 false——fail 方向虽安全（chat 忘传走串行、run 忘传丢并行优化），但属于靠约定维持的状态。

**移除方向**：审批 hook 已归通道所有者（chat 挂 ToolPermissionHook / run 挂 IpcPermissionHook），工具执行调度同样是通道决策——后续把调度决策上移到应用层（chat 传串行、run/subagent 传并行，例如 AgentConfig 显式 ToolExecutionPolicy 或 AgentCreationOptions 直接传最终值），工厂不再派生，此字段即可删除。时机建议与 D5=b（chat 子代理审批透传，ITerminalLease 前置项）或下一次装配面调整一起做；单独做收益小。

**约束**：删除时不得回退 fail-toward-serialization 的默认方向（chat 侧遗漏的最坏后果必须是串行而非并行）；`AgentFactoryJudgmentMatrixTests` 的四象限断言随派生逻辑一同迁移到应用层测试。

### 51. run 在 stdout 消费者死亡后挂死（2026-11-27 验证发现，两次复现）

**现象**：`insighta run`（IPC Default）的宿主（事件流消费者）进程意外死亡后，run 子进程不退出而是**挂死**——agent loop 卡在下一轮 LLM 调用，日志止于 `Round N started`，todos 不再推进，CPU 缓慢增长。验证中两次独立复现（会话 `074f59a59af3`，driver 死后 run 分别卡 Round 8 / Round 9 各 10+ 分钟）。

**根因分析**（互证推断）：宿主死 → run 的 stdout 管道读端关闭 → `RunJsonlWriter` 事件流写入阻塞（broken pipe）→ agent loop 停止推进。stdin EOF 有 fail-closed 处理（权限 Deny），**stdout broken pipe 无处理**。对照组：stdout 直落文件（无管道依赖）的 run 正常完成。

**待办**：
- [ ] `RunJsonlWriter.WriteAsync` 捕获管道写入失败 → 优雅退出（或降级为「仅日志/仅落盘」继续执行到任务结束再退出，拍板二选一）
- [ ] 桌面宿主崩溃时 run 子进程泄漏的同族风险确认（desktop 侧长任务被宿主 kill 后进程树清理是否依赖此路径）

**证据**：`D:\test\verify-20261127\`（REPORT.md §T5b/T5d、out/t5*.jsonl、logs 022/025/027）。driver 自身死亡原因（环境层面，无 traceback）列为开放项，与 CLI 无关。

### 52. TodoStopPolicy 判据可被模型自行架空（2026-11-27 验证发现，设计局限记录）

**现象**（会话 `074f59a59af3`，T5e）：40 篇笔记长任务中，模型中途用 `write_todo` **全表替换**清单（38 项替换成 1 项后清零），停止判定查 todos 时已空 → 轻推与 `MaxRoundsWithUnfinishedWork` 均未触发 → `Natural` 放行，剩余 20+ 项任务实际未完成。

**定性**：`write_todo` 整表替换是设计语义（v2.6 路线 D+）、模型行为合规，但意味着 **TodoStopPolicy 的判据可被模型自身行为架空**——长任务下模型只要重建清单即可摆脱轻推。这是 Anthropic 长任务失败模式（模型见 todo 有剩余即宣布完成）的变体。

**候选缓解**（未拍板，先记录）：
- [ ] TodoStopPolicy 比对替换前后未完成项的任务语义（成本高，误判风险）
- [ ] 对 turn 内清单替换计数，异常频次（如单 turn 多次全表替换且净减少未完成数）注入提醒
- [ ] 仅记录为已知局限，观察真实会话出现频率后决定

### 53. StopDecision 注入文本换行符混用（2026-11-27 验证发现，小修）

`TodoStopPolicy` 注入的 `<system-reminder>` 文本中：标签与首行用 `\n`，todo 清单行用 `\r\n`（格式化时字符串来源不一致——清单行疑似 `Environment.NewLine`）。不影响功能，统一为 `\n` 即可。定位：`TodoStopPolicy` 构建注入文本处。验证证据：会话 `8d40e12c116f` messages.jsonl line 10。

### 54. 空会话目录残留排查（2026-11-27 验证发现，低优先）

`~/.insighta/sessions/e2485be636bf` 目录存在但无 `messages.jsonl`（也无任何文件），来源未明。候选：会话目录创建早于首条消息落盘 + 启动早期失败（如 chat 非交互 crash、run 快速失败）残留。排查方向：会话目录创建时机（是否应该惰性创建到首条消息落盘时）；顺带确认有无同族空目录积累。

## 当前优先级

已完成：Dashboard 拆分与 Anthropic 归一化（#17），MCP Telemetry tag 命名分层与去重（#12），delegate_batch 并行委托（#36），pi 外部子代理派发形态（#37，RPC 明确不做），todo 工具与桌面任务面板（#35，验收全过 2026-11-12），run 通道 × 策略收束（Step 3，f034d1f），subagent 正向投影与 adapter 单例化（55ca548 / 2e43b62），subagent 审批透传 v1 run 侧（#41，da31aec），subagent 实时状态通道 + Details 落盘（#34 S1-P2，d60002a）。**stop 判定 Step 1 + AgentFactory 通道无关化已合入（a24602b / 145843e，分支 refactor/agentfactory-kernel）并于 2026-11-27 完成自主实弹验证：T1 stop 轻推全链路 PASS（NudgedThenStopped + system_injection 注入落盘 + 官方脚本判定 PASS）、T2 full_access 无人值守 PASS（零审批 + delegate 子代理）、T3 resume 权限持久化零审批 PASS、T5c 对照组确认 ReasonHint 依赖管线装配；详见 `D:\test\verify-20261127\REPORT.md`。**#38 sessions delete 文件锁（b2808d2）与 #49 chat ask_user 卡住（串行 clamp）已闭环。后续可观测性工作保留 Agent Dashboard 的 Turn 指标、低基数行为指标评估和 Jaeger Trace Drilldown；见 `observability/observability-design.md` §8。

1. Subagent 权限补齐（#34 S2）：per-agent deny patterns + 拒绝原因枚举化 + `insighta subagents` 命令面查漏；审批透传 v1 已落地（#41），chat 侧与 run 级集成测试是其后续。
2. Subagent 审批透传后续（#41）：chat 侧 Passthrough（Live 暂停 + 全局提示锁 + TerminalSubagentChannel，先补既有串行+Live 实机回归——串行 clamp 落地后此回归条件已具备）；run 级自动化集成测试（RunProtocolTests 锁实弹路径，可将 2026-11-27 验证 driver `D:\test\verify-20261127\driver.py` 沉淀为测试资产）；config 命令面（元培手动）。desktop source 身份展示已完成（见 #41 明细）。
3. **run 进程健壮性（#51 + run 取消传播，同族合并）**：① stdout broken pipe——宿主死亡后事件流写入阻塞导致 agent loop 挂死（#51，两次复现）；② stdin EOF → CancelAll 只 deny 挂起权限，不取消嵌套子代理 LLM 流式调用（AgentLoop 零 OCE 捕获 + IPC 权限 TCS 不响应 token），delegate_batch 运行中关 stdin 进程 30s 不退出。修法方向：写入失败/取消统一走 run CTS.Cancel()，AgentLoop/ToolCallExecutor 在 LLM 调用层观察 token。冒烟实证：`tools/smoke-abort.py`（2026-11-16）、`D:\test\verify-20261127\REPORT.md` §T5b/T5d。
4. Stop Decision Step 2 Hard 档：裸 run/FullAccess + MaxStopHookBlocks + `StopHookGaveUp`（Step 1 Soft 档 2026-11-27 实弹全过，条件成熟）；desktop 消费 `Result.Reason`（「继续跑？」弹窗数据源已就绪）。#52 TodoStopPolicy 判据可被模型全表替换架空——先挂账观察真实频率，见 #52。
5. Agent 安全增强（#14）：优先完成 Phase 2 L1 敏感路径保护——按 `SecurityConfig.SensitivePaths` 拦截 `read_file` / `grep` / `write_file` 等结构化工具；L3 结果脱敏已完成。
6. CLI 命令面与健壮性：#40 根 --help 子命令清单、#29 遗留 chat 管道 stdin crash（2026-11-27 T4 再次复现）、#53 StopDecision 注入文本换行符统一（小修）、#54 空会话目录排查（低优先）。#35 遗留 BOM 读取加固已于 #48 ReadAllBytesSafe 落地（2026-11-27 核实闭环）。
7. 运行时用量：区分流式模型未返回 token usage 与真实的 0，并继续推进 #16 的用户、会话与模型用量审计设计。
8. 可观测性：补充 Agent Dashboard 的 Turn 指标与 Jaeger Trace Drilldown；context compaction、每 Turn 工具链长度、AskUser 频率仅在确认语义后新增低基数指标。
9. Memory 自动注入校准：基于已记录的候选与入选/淘汰原因，根据真实会话调整门槛与身份查询兜底策略。
10. Hook：明确取消/中止场景的 Agent 事件契约。

Agent 服务生命周期已完成当前阶段决策：私有 Provider 支持 Singleton/Transient，不支持 Scoped；见 `architecture/agent-service-lifetime.md`。
