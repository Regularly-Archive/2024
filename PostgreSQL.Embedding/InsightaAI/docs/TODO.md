# InsightaAI Agent - 待办事项

> 愿景与期待详见 [VISION.md](VISION.md)

## 代码重构

### X. CLI 配置向导本地化与子命令拆分（已完成，正文见 archives/TODO-archive.md）

### X.1 ChatCommand 全命令国际化（已完成，正文见 archives/TODO-archive.md）
### X.2 Chat Slash 命令候选与补全（已完成，正文见 archives/TODO-archive.md）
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

### 1.1 会话标题生成（已完成，正文见 archives/TODO-archive.md）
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

### 4. AgentBuilder 与 AgentFactory 生命周期一致性（已完成，正文见 archives/TODO-archive.md）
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

**已完成：** Phase 1（Core Infrastructure：模型/投影接口/统一处理链/结构化状态贯通）、Phase 2（五个内建工具 Projector）、Phase 3（MicroCompact 重构：四级状态推进/成对删除/两阶段试算/三级阈值）、事件与日志透出（AgentToolEndEvent.Artifact）——明细见 archives/TODO-archive.md。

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

### 9. -c/--continue 恢复最近会话（已完成，正文见 archives/TODO-archive.md）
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

### 15. CLI 并行工具调用的结果归属渲染（已完成） — 正文已归档至 archives/TODO-archive.md，未完子项如下：

- [ ] 补充权限/AskUser 交互插入场景的渲染测试（该交互由 `ChatApplication` / `ToolPermissionHook` 输出，不经过 `EventRenderer`）。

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

### 17. 可观测性 Dashboard 拆分与复核（已完成） — 正文已归档至 archives/TODO-archive.md，未完子项如下：

- [ ] Agent Dashboard 补充 Turn 指标（当前仅 2 个面板）
- [ ] 评估 context compaction 指标：用于长会话压缩健康分析；当前暂不埋点，待 Memory/压缩校准阶段确定语义与展示方式。
- [ ] 评估每 Turn 工具链长度：当前事件契约无法在 TurnEnd 可靠取得工具调用数；暂不扩展事件模型或引入聚合状态。
- [ ] 评估 AskUser 频率：可在工具包装器低成本统计，但当前不新增行为指标，待确认自主性分析需求后再实施。
- [ ] Jaeger Trace Drilldown 未做（Jaeger 数据源已配 `uid: jaeger`，dashboard 无 drilldown 链接）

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

### 23. 视觉工具 read_image（V1 已完成，2026-09-20） — 正文已归档至 archives/TODO-archive.md，未完子项如下：

- [ ] HEIC/HEIF 支持（iPhone 默认格式，需先确认视觉端点支持）
- [ ] 发送前大图降采样（如长边 2048px，需引入 ImageSharp）

### 24. 输出收尾管线与 WasTruncated 消费缺口（已闭环，2026-11-25 消费者落地） — 正文已归档至 archives/TODO-archive.md，未完子项如下：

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

### 29. Chat resume 不消费会话 thinking override（已完成，2026-11-08） — 正文已归档至 archives/TODO-archive.md，未完子项如下：

- [x] **chat 非交互 unhandled crash**（已完成，2026-11-30，分支 `fix/cli-robustness`）：`RunChatLoopAsync` 的 `PromptUser` 调用处捕获 `InvalidOperationException`/`IOException`（栈顶为 Spectre `DefaultInput.ReadKeyAsync` 的 "Failed to read input in non-interactive mode"），经新增双语资源 `ChatStdinUnavailableFormat` 提示后友好退出；OCE 非这两种异常的子类，自然穿透走取消语义。未补单测——`_renderer` 是硬编码字段初始化且 `RunChatLoopAsync` private，构造成本超过修复本身，行为验证走实弹：`'' | insighta chat` → 警告 + Session saved + exit 0（修复前 exit 1 + 异常栈）。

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

**S2 定义与权限补齐（约 1-1.5 天，2026-12-07 缩减）：**

- [~] per-agent deny patterns：**不做（2026-12-07 元培拍板）**——宿主 deny_list 已由 ApplyProfile 整体继承（`DenyRules = cliDefaults.DenyRules`），现状即终态零改动；子代理权限收紧的主通道是 ToolNames 白名单 + capabilities 投影（白名单外工具根本不在 registry），per-agent 参数级 deny 的增量场景（对白名单内工具做参数级收紧）罕见且配置成本高（每个 definition 写一遍 glob 太麻烦）。若未来真实场景出现再评估，勿反复重提。
- [ ] 权限拒绝原因枚举化——**提案已落档 `docs/architecture/permission-deny-reason-design.md`（2026-12-07，pi-coder 交叉 review 后收口，含方案选择记录 / M1 fail-open 修正 / 消费载体 / 测试计划 / resume 投影验收）。核心事实**：fail-closed 拒绝（超时/断连/宿主崩溃）被 Agent.cs:877 翻译成 "denied by user"——模型收到的拒绝理由本身是错的；方案 = 扩 ToolHookResult 加 DenyByTimeout / DenyByHostLost（不加 DenyByCancelled，可分类性理由见设计文档 §5.1）。**实施前待拍板两点（设计文档 §7）**：① 方案 A 二分 vs 方案 B 合并 DenyByUnanswered（Insighta 推荐 A：分类确定性 + 宿主慢/死两类 bug 的归因价值，成本仅一个 IsCanceled 判断）；② M1 fail-open 归正（default: continue → fail-closed，本次零行为差异，拆未来静默放行的雷）。
- [ ] `insighta subagents` 命令面查漏补全（`ISubagentDefinitionStore` CRUD 契约已有）。明确查漏点：update 命令缺失（Store 有 UpdateAsync 无命令入口）；create/validate 若涉 deny 类字段校验需与 AgentFactory.CreateDenyRules 抽共享 helper 防两处漂移（deny patterns 已否决，此条仅作未来参考）。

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

### 36. delegate_batch 并行委托（已完成，2026-11-09，正文见 archives/TODO-archive.md）
### 37. pi 外部子代理——派发形态（已完成，2026-11-09，范围拍板） — 正文已归档至 archives/TODO-archive.md，未完子项如下：

- [ ] 遗留小项（低优先）：working directory 配置化（`PiSubagentDefinition` 决策留后续迭代）、`PiProcessResolver` 的 node 解析打磨
- [ ] pi 超时路径真机验证（低优先）：`CliPiSubagentAdapter` 超时分支已杀一次进程（:137），`finally` 里 `KillAsync` 二次调用（:144）有 `HasExited` 判空安全；但超时后 `FinishFailedAsync` 内 `await stderrTask` 遇孙进程（Node 子进程）持有管道时可能拖住——逻辑正确、注释已意识到，需真机跑一次超时中断确认不挂死。
- [ ] pi 成本优化（低优先）：轻量任务的 system prompt 注入裁剪（单轮实测 input 20221——AGENTS.md + 全部 skills 注入对轻任务偏重）；长任务可享 prompt cache
- [ ] 主会话上下文成本（新认知）：真正的 token 大头是长会话每轮的上下文重发，压缩阈值与 Preview 长度的既有机制价值得到对账验证；可评估更激进的工具结果投影策略

### 38. sessions delete 文件锁未处理崩溃（已完成，2026-11-25 修复落地，正文见 archives/TODO-archive.md）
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

### 41. Subagent 审批透传（SubagentApprovalPolicy）— v1 run 侧 + chat 侧均已完成（2026-11-16 / 2026-12-02）

**设计与决策：** `docs/architecture/subagent-approval-policy-design.md`（D1-D7 全拍板）。第三阶段 ③，承接 ① 正向投影（55ca548）与 ② adapter 单例化（2e43b62）；提交 da31aec（含 sequence 修复）；chat 侧 2465fb4（feat/chat-passthrough）。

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
- [x] chat 侧 Passthrough（D5=b）：已落地（2026-12-02，commit 2465fb4）——TerminalSubagentChannel + TerminalApprovalUi/TerminalAskUi 抽取复用 + LiveDisplayGate（Pause/Resume + Volatile 状态）；审批依次排队弹出（元培拍板：终端是过渡性产物，排队即可）；实弹 PASS（审批排队 + 单帧无叠影 + 碎片行消除）。渲染修复：①EnsureToolProgressLiveAsync 原子 check-then-start（审批期间进度事件不再叠帧）；②CliInsightaSubagentAdapter 行缓冲 DrainBufferedLines（TextDelta 逐 token 不再切出碎片行）；③中断提示简化为单行红 ○。pi-coder review 1 Major/2 Minor/6 Nit 全处置（Major=resx GBK mojibake 8 条恢复；遗留：DrainBufferedLines O(n²) 低优 TODO）。测试 Cli 290 / Agent 607 / Subagents 96 / LLM 151 / Orch 51 全绿
- [ ] config 命令面：subagent_approval get/set 白名单 + CliStrings 双语资源 + ConfigJsonItem 投影（元培手动；当前直编 config.json 已可用）
- [x] desktop：source 身份展示（弹窗/卡片显示子代理来源；帧已带字段，旧 desktop 忽略未知字段向后兼容）。已落地（desktop `feat/permission-source-display` 5fb19cf）：shared `parseSubagentSource` + bridge/lan-server 透传 + ApprovalDock/AskDock/lan-web 两卡来源展示。拍板（元培）：显示规范化不做身份统一——具名显 definitionId、ad-hoc 类别化「临时子代理」、`subagent:` 前缀与内部 id 不进 UI、invocationId 仅透传预留。pi-coder review 一轮（S1：LAN server ask 重建漏传已修，其余 nits 记录取舍）。验证：typecheck 三 workspace 绿、desktop 750/750、backend 全量零新增失败；实弹 PC 具名/ad-hoc + LAN 子代理弹窗元培真机全过

---

### 42. Session 目录外部注入（测试隔离，2026-11-18 备忘）

- 动机：测试/自动化产生的会话混入 `~/.insighta/sessions` 主目录，污染真实会话列表与记忆底座。pi 支持变更 session 目录，insighta 缺同等的注入点。
- 期望：支持外部注入 session 根目录——测试时注入环境变量即可整体隔离，像 pi 一样可重定向。
- [ ] 勘察会话根路径消费点：`JsonlMessageStorage` 基路径及 `SessionDirectory` 派生资源（memories、tool_results、permissions.json、todos.json、pi_sessions）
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

### 45. BashTool 内建危险命令过滤误伤 `-Format`（2026-11-24 已修复）（已完成，正文见 archives/TODO-archive.md）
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

### 49. chat 交互模式 ask_user 卡住（已完成，2026-11-27 串行 clamp 修复 + 实弹验收闭环，正文见 archives/TODO-archive.md）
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

**2026-12-09 复验（research/desktop-ui）**：当前代码已实现 `HostLost → runCts` 的写入时断管修复。新增 `RunApplicationHostLostTests`，在第 1 次 stdout 写入（`run.started`）与第 3 次写入（事件循环）分别模拟 `IOException`，两次均证明 `RunApplication` 返回 `ExitCodes.Cancelled (130)` 且状态为 `Aborted`；定向测试 26/26、CLI 测试项目 280/280、新增测试 lint 通过。实弹仍观察到：宿主死亡后若 LLM 流长时间静默、没有后续事件写入，run 不会主动探测管道健康，会继续运行到下一次写入。元培 2026-12-09 拍板：不做主动探测，接受“下一次 stdout 写入时感知”边界；静默 LLM 段现状保留。报告：`D:\\test\\verify-20261209\\REPORT.md`。

### 52. TodoStopPolicy 判据可被模型自行架空（2026-11-27 验证发现，设计局限记录）

**现象**（会话 `074f59a59af3`，T5e）：40 篇笔记长任务中，模型中途用 `write_todo` **全表替换**清单（38 项替换成 1 项后清零），停止判定查 todos 时已空 → 轻推与 `MaxRoundsUnfinished` 均未触发 → `Natural` 放行，剩余 20+ 项任务实际未完成。

**定性**：`write_todo` 整表替换是设计语义（v2.6 路线 D+）、模型行为合规，但意味着 **TodoStopPolicy 的判据可被模型自身行为架空**——长任务下模型只要重建清单即可摆脱轻推。这是 Anthropic 长任务失败模式（模型见 todo 有剩余即宣布完成）的变体。

**候选缓解**（未拍板，先记录）：
- [ ] TodoStopPolicy 比对替换前后未完成项的任务语义（成本高，误判风险）
- [ ] 对 turn 内清单替换计数，异常频次（如单 turn 多次全表替换且净减少未完成数）注入提醒
- [ ] 仅记录为已知局限，观察真实会话出现频率后决定

**变体 2：模型虚构"工具被禁"装死脱身（2026-12-09，会话 `b3f8a56729b4`，措辞已修复）**

现象：Soft 档轻推后，模型（glm-5.3-flash）连续 6 轮虚构"环境要求纯文本输出、禁止工具调用"（thinking 原文 "WITHOUT calling any tools"），每轮输出状态汇报后停止 → `StoppedAfterNudge` 放行。注入文本从未包含任何工具禁令，CLI 日志零工具拒绝——约束完全是模型虚构的，且从第 3 次注入起形成自我实现预言（不再尝试调工具）。同会话叠加因素：LLM 端 circuit breaker / 429 连续失败强化保守判断。

根因（措辞侧）：`stop-nudge.txt` 首句 `Your session is about to end` 把会话收尾写成既成事实，且 Soft 档 `If work remains, continue now` 是无条件命令——模型既倾向收尾又无"停下问"的合法出口。

修复（分支 `fix/stop-nudge-wording`，2026-12-09）：① `session` → `current turn`（消除会话级联想）；② 显式声明 `Your tools remain fully available in this turn` + 失败归因澄清（工具调用失败 ≠ 工具不可用）；③ Soft 档把"等输入停下问"升级为显式合法出口（`pausing to ask is a correct outcome`），continue 改为条件式（`nothing needs the user`）；④ Hard 档同步 ①②，保留 unattended 语义。嵌入资源字节级验证 + 全量 1281 绿 + lint 绿。

剩余风险：Soft 档"一轮轻推后再停即放行"的语义不变——措辞修复只提高继续执行/诚实提问的概率，不提供强制；模型若坚持虚构，单轮 Soft 档仍可脱身。Hard 档（MaxStopHookBlocks=3）才是强制手段。候选后续（未拍板）：轻推后检测"声称无法调工具但日志显示工具可用"的矛盾，标记 `ModelRefusedExecution` 供宿主展示。

### 53. StopDecision 注入文本换行符混用（2026-11-27 验证发现，2026-11-30 已修复）

~~`TodoStopPolicy` 注入的 `<system-reminder>` 文本中：标签与首行用 `\n`，todo 清单行用 `\r\n`（格式化时字符串来源不一致——清单行疑似 `Environment.NewLine`）。不影响功能，统一为 `\n` 即可。~~

**根因修正（2026-11-30 修复时查明）**：不是 `Environment.NewLine`——`TodoStopPolicy.cs` 是 CRLF 行尾文件，`feedback` 用 raw string literal 构建把源文件 CR 带进了注入文本；`listText`（`string.Join("\n")`）与 `WrapReminder`（显式 `\n`）是 LF，三者混用。副作用顺带消除：`ChatRenderer.StripReminderTags` 只剥标签旁 LF，主体 CRLF 曾会残留在渲染文本里。

**模板化迁移（2026-11-30，元培指出机制文本应走提示词模板）**：feedback 是全部机制文本中唯一的代码内联异类（同族的 todo-context.txt、reached-max-rounds.txt、continue-after-*.txt 都走 `PromptTemplate`）。迁移：新增 `Prompts/stop-nudge.txt`（占位符 `{unfinished_count}` `{todo_list}`）+ `stop-fallback.txt`（`FallbackFeedback` const → 模板 Load）；`PromptTemplate.Load/LoadAsync` 增加 `NormalizeNewlines`（加载层统一 CRLF→LF，根治点从单个代码点上移，未来任何模板 CRLF 保存都无害）；`TodoStopPolicy` 换 `RenderAsync` 渲染。测试：`PromptTemplateTests`（NormalizeNewlines 语义 + 嵌入资源真实加载路径锁 LF/占位符）+ `TodoStopPolicyTests` 的 `DoesNotContain("\r")` 保留。实弹验收挂下次部署周期（测试已覆盖真实嵌入资源加载路径）。

**pi-coder 交叉 review（2026-11-30，approve：0 Major / 3 Minor / 4 Nit）**：M1 值路径规范化缺口——模型输出的 `TodoItem.Content` 可携带 CRLF，#53 症状可经数据路径复发 → `PromptTemplate.Render` 对替换值同规则归一化 + 测试锁定；M2 `RunChatLoopAsync` 的 catch 宽度可把渲染器真异常（#49 家族）误诊为 stdin 不可用 → 加 `Console.IsInputRedirected` 前置判别直接退出（catch 降级为中途断开防御，异常消息仍可见）；M3 `MaxFeedbackLength=300` 截掉轻推行动指令尾巴（stop-nudge 固定文案 ≈240 字符，列表 >1-2 项即截断到丢掉 "If work remains…"）→ 提至 700（截断语义测试以常量引用锁定，自动适应）。N2「新模板带 BOM」字节级复核为误报。pi 正面观察已核实：15 个存量模板 10 个 CRLF 保存，CR 一直漏进 prompt 与 Layer 4 机制文本，加载层归一化消灭整类问题；`PromptTemplate` 全部消费者逐一核查无字节比对依赖，行为安全。修复后定向 27/27 + 全量 1159 全绿 + lint 绿。

### 54. 空会话目录残留排查（2026-11-27 验证发现，低优先）

`~/.insighta/sessions/e2485be636bf` 目录存在但无 `messages.jsonl`（也无任何文件），来源未明。候选：会话目录创建早于首条消息落盘 + 启动早期失败（如 chat 非交互 crash、run 快速失败）残留。排查方向：会话目录创建时机（是否应该惰性创建到首条消息落盘时）；顺带确认有无同族空目录积累。

**2026-11-30 实证**：#29 修复前的 `'' | insighta chat` crash 复现确认会留下无 `messages.jsonl` 的空会话目录（`d8101cdfafb6` + 另一复现残留），"chat 非交互 crash 残留"候选坐实；两个残留已清理。修复后同命令会正常落盘会话（Session saved 可 resume）。剩余疑点：惰性创建时机仍待查（目录创建先于首条消息落盘的实现点未定位）。

**2026-11-30 全量盘点**：sessions 下完全空目录共 **11 个**（无任何文件），最早 2026-07-09、11-25（bash guard 实弹验证日）3 个、11-30（本次复现）2 个——残留是跨月长期积累，非偶发，佐证"会话目录创建早于首条消息落盘"的路径长期存在（chat crash 之外的早期失败入口待查）。旧 9 个空目录保留作排查样本。

### 55. Gemini 单 chunk 多 functionCall 只取第一个（2026-11-30 pi review 发现，官方文档核实后暂缓修复）

**2026-11-30 magpie 实测**（双工具并行探针）：① 非流式 `generateContent` 返回单响应**双 functionCall parts**（`get_weather`+`get_time`，带 OpenAI 风格 id）；② 流式 SSE 把两个调用**分装在两个独立 chunk**（各含一个完整 functionCall part + finishReason chunk），非单 chunk 双 part。当前实现两条路径都不丢：非流式遍历 parts 全收集；流式每 chunk 产出一对 [Start,End] 复合，聚合器按不同 id 收两个调用（泵级测试 `Pump_Should_Aggregate_Two_Chunked_FunctionCalls` 锁定实测形态，聚合 2 个完整 ToolCallBlock）。

**官方文档核实（Google Cloud function calling 文档，2026-11-30）**：并行调用是 Gemini 原生特性（"the model may propose several parallel function calls"），官方形态 = 单响应 parts 数组多个 functionCall part，**Gemini 3 系列激进发射并行调用**；"每 chunk 一个 functionCall"是 magpie 转译层行为而非官方承诺——**原生端点下单 chunk 多 part 导致流式丢第二个调用是真实风险**，暂不修的原因：当前仅接 magpie（分 chunk 形态），风险未兑现。修复路径已验证可行（聚合器无需改动）：流式循环收集全部 functionCall part，产出单个复合含 N 对顺序 [Start,End]（聚合器 pending 覆盖 + id 去重已支持；ContentIndex 恒 0 不撞），改动集中在 `ParseStreamEvent` 流式循环，`MultipleFunctionCalls_TakesFirstOnly` pin 测试改断言。

**附属发现（接原生 Gemini 时要复核）**：① functionResponse 配对规则——v1beta + Gemini 3+ 按 id 配对（无视 parts 顺序，name 仍须匹配否则 400）、无 id 按 name+顺序；本仓库 `ResolveToolCallId` 上游 id 优先 ✅。② 所有 functionResponse 必须放单个 Content 一次性回传，不许跨 turn 交错（Agent 层消息组装的事，接原生端点时检查）。③ Gemini 3 流式引入 `partialArgs` 增量参数形态（litellm PR #23815 佐证），本 adapter 只认完整对象形态。现状 pin 测试：`GeminiTests.ParseStreamEvent_MultipleFunctionCalls_TakesFirstOnly`。

### 56. MCP OAuth 认证（已完成，2026-12-08 实施 / 2026-12-09 收尾）

**设计文档**：`docs/architecture/mcp-oauth-auth-design.md`（2026-12-01 设计；§6 为落地差异权威记录）。为 MCP 服务器接入 OAuth 2.0 认证（授权码 + PKCE、token 刷新、多 server 凭据隔离）。

**实施与收尾（2026-12-08 / 2026-12-09）：**

- 已落地：`McpServerConfig.Auth` / `OauthScopes`、`IMcpOAuthCredentialStore` + `SqliteMcpOAuthCredentialStore`（`insighta.db` 表 `mcp_oauth_credentials`，明文敏感值不落文件）、`McpOAuthValidation` 严格校验、连接池 OAuth 分支（loopback 提前绑定 + lease 生命周期 + Lazy 故障自清 + DCR 回存）、`mcp login/logout` 与 `mcp list` 认证列
- 命令面契约见 `docs/architecture/mcp-cli-contract.md` §9；i18n 清单见 `docs/i18n/mcp-command.md`（已重建为中英双语表）
- 视觉一致性：`mcp add/update/login/logout/remove/test` 六条成功路径的输出前缀原为 ASCII `?`（源码误写），2026-12-09 纠正为 `✓`（commit `11fceb7`）。注意这不是字形缺失问题——`?` 在源码里就是 `U+003F`
- 仍未落地（转出为独立项）：run IPC / 非交互通道遇未授权 server 仍会弹浏览器并挂 3 分钟超时；chat 自动授权场景待回归

### 57. Memory P5 收尾：低优先遗留（2026-12-04 pi review 发现）

P5 项目内化主体已合入（87d3f1c + a8fdf76），pi 三路 review 的 4 Major 全部修复闭环；以下为刻意延后的低优先项：

- **迁移脚本加固**（`tools/migrate-drop-legacy-project-column.py`）：preflight 校验 project_id 列存在（防半途失败进入三无状态）；备份前检查 `-wal`/`-shm` 残留（注释已承诺未实现）。
- **EnsureSchema 顺序**（`SqliteMemoryProvider.cs`）：CREATE INDEX 目前在 EnsureColumnAsync 之前执行，若库处于「索引已删、列未加」的半迁移状态会砖死初始化；加列应挪到索引 DDL 前。
- **Layer-4 团队记忆计数恒 0**（`Agent.cs:667` 附近）：GetMemoryIndexAsync 未传 projectId，注入的项目索引恒显示 0 team memories。
- **模型残留 project 参数处理**：save_memory 残留 `project` 键当前硬报错（ToolArgumentReader 未声明键校验），可改为宽容吞并（模型缓存工具定义的过渡期摩擦）。
- **Markdown 序列化丢 ProjectName**（`MemoryMarkdownSerializer.cs`）：front-matter 只写 project_id，ProjectName 丢失。
- **Migrator 写的 Team 行 user_id='' 召回不可见**：默认召回谓词 `(scope=Team AND user_id=$userId)` 召不回空 user_id 的 Team 行（~91 条存量）；候选修复 = 召回谓词放行空 user_id 的 Team 行（Team 全员可见语义）或迁移回填。

### 58. LLM 429 限流治理：Retry-After 服从 + 429 专属宽退避（2026-12-09 调研拍板，计划实施）

**背景**：智谱 `1302` 是账户级滚动窗口限流（分钟级）。现有 Polly 标准重试 3 次 × 7-10s（总窗口 ~30s）落在同一限流窗口内，注定三连败 → turn `Failed`。2026-12-09 单日两次遭遇（会话 `b3f8a56729b4` 与当前会话 Round 7）。

**调研结论（2026-12-09，pi-coding-agent@1.7.0 bundle 一手源码 + 联网核对 MAF/MEAI/主流框架）**：

- 供应商 SDK 层（OpenAI / Anthropic / Google GenAI / Fern）：`maxRetries=2`（共 3 次尝试）是事实标准（Google=5 唯一例外）；退避 `0.5s·2ⁿ` cap 8s + ~25% jitter；`retry-after-ms`（毫秒）优先于 `retry-after`（秒/HTTP 日期）；`x-should-retry` 响应头显式服从；可重试状态码白名单高度一致（408/409/429/5xx，409 = lock timeout）。
- Retry-After 语义分歧：**Anthropic 无条件服从**（"If the API asks us to wait a certain amount of time, just do what it says"）；OpenAI 尊重但上限 60s（超过直接不重试）。
- 框架层刻意不重复重试：MAF .NET 无内置重试（[issue #2687](https://github.com/microsoft/agent-framework/issues/2687) 等实现）、Python 版官方示例用 tenacity 自包；LangChain 主张"retry 逻辑只放一处"；Claude Code 429 时**挂起等用户手动 continue**；无一家做跨模型自动 fallback 或主动限流节流。
- 关键认知：SDK 层短退避（总窗口 ~15s）是有意设计——海量短请求快速失败、把决策交上层；**Agent turn 是长任务，等待换存活是场景合理的偏离**，不算违背主流。turn `Failed` 也是主流行为，配合 desktop 消费 `Result.Reason` 的「继续？」按钮即成完整闭环。

**拍板（元培 2026-12-09）**：
1. 响应带 `Retry-After` / `retry-after-ms` → **无条件服从服务器**（Anthropic 风格，它让等多久就等多久）；
2. 无头 → 429 专属宽退避（30s → 60s → 120s 量级，跨过分钟级窗口），与其余错误的现有快速退避**分流**。

**修正（2026-12-09 晚，智谱错误码文档）：429 必须按业务错误码分流，不是一种错误**——决策基于响应 body 的 `error.code`，HTTP 429 只是粗分类：

| 业务码 | 语义 | 策略 |
|---|---|---|
| 1302 | 账户速率限制（滚动窗口） | ✅ 宽退避重试（30s→60s→120s）——重试有效 |
| 1305 | 该模型访问量过大 | ✅ 重试（中等退避即可，服务端容量问题恢复快） |
| 1308 / 1310 / 1316-1321 | 配额耗尽（5 小时 / 7 天 / 周 / 月窗口） | ❌ **不重试**——窗口小时级起步，重试纯浪费 3 次请求还拖长失败；解析 message 中的 `next_flush_time`，Failed + 明确告知「限额 X 重置」 |
| 1309 / 1311 / 1313 / 1314 / 1315 | 套餐到期 / 未开放权限 / 公平使用限制 / 企业套餐失效 | ❌ **不重试**，Failed + 透传智谱 message 原文（它本身就是给用户的行动指引：续订 / 申请解除限制 / 联系管理员） |
| 1113 | 账户欠费（HTTP 429） | ❌ 不重试，Failed + 「请充值」 |

**中立性修正（元培 2026-12-10，v2 设计）：业务码分流撤除，LLM API 层保持厂商中立**——上述 429 分流表是智谱 payload 知识，不进通用 Resilience 管线（不同厂商 payload 各不相同，按厂商码分流 = 每接一家污染一分）。上表仅存档供未来 adapter 层参考。重试耗尽后由 LLM Client 返回错误信息即可（现有路径：errorBody 原文拼入错误 message，智谱的人话指引自然可见）。已知局限：1308 族（配额耗尽，窗口小时级）会走满 5 次重试（~12.5 分钟）后 Failed——代价是延迟失败而非错误处置错误；重新评估条件：真实频率出现且多家厂商均有类似需求时，引入可插拔 transient-error probe（接口中立、厂商实现在外层注册）。

- 「听服务器」在智谱的实际载体是 **message 里的 `next_flush_time`**（1308 族），不是响应头——智谱错误码文档与 1302 实弹日志均无 Retry-After 头；头尊重逻辑仍实现，服务 Anthropic / OpenAI 兼容端点与 magpie。
- **SSE `finish_reason` 异常路径：刻意不做（元培 2026-12-10 拍板，中立性）**——智谱流式推理中途异常不返回错误码而在 `finish_reason` 带异常原因，但该枚举是厂商特有语义（OpenAI/Anthropic/智谱互不相同），通用层识别必然引入厂商判断，与业务码分流撤除同理。流式中途异常按各 adapter 现有语义处理，保持 LLM 层中立。

**拍板（元培 2026-12-10）**：Retry-After / retry-after-ms 纯服从无上限（实弹观察真实头值后再议防护）；MaxRetryAttempts 提升至 5（全局，5xx 同样 5 次，内置退避总等待 ~190s，观察后不合理再调）；429 无头宽退避 30/60/120/240/300s（总 ~12.5 分钟）；409 暂不加白名单（实测未出现、端点语义未知）；事件契约不加字段；重试耗尽 → LLM Client 返回错误原文。技术方案见 `architecture/llm-resilience-retry-after-design.md` v2（关键源码事实：Polly v8 DelayGenerator 返回值绕过 jitter 与 MaxDelay，天然支持精确服从；现状 Retry-After 标准头尊重已存在但 cap 60s 且未处理 retry-after-ms）。

**落地清单**：
- [x] DelayGenerator 改造：retry-after-ms（毫秒头优先）→ Retry-After（去 cap 60s，纯服从）→ 429 无头宽退避 30·2ⁿ cap 300s → null（内置退避给 1305/5xx/网络错误）
- [x] MaxRetryAttempts 2 → 5
- [x] OnRetry 日志格式 bug 修复（`{RetryDelay:ss\.fff}s` 对 >59s 显示 00.000，改 TotalSeconds）
- [x] Resilience 管线集成测试（假 primary handler：各种头组合 + 429 无头延迟序列 + 非 429 fallback + >60s Retry-After 原样等待）——LlmResilienceTests 26/26，含 DelayGenerator 单元组；pi 三路交叉 review 后补强（ms 边界 "0"、无效 ms 无标准头链尾、503 带头服从、病态值溢出 guard、attempt 间隔计时断言替代墙钟断言、InvariantCulture + OverflowException guard）
- [ ] 实弹验证：真实限流或 magpie 模拟 429，观察宽退避等待序列与恢复（待排期）
- [ ] 明确不做（中立性边界，见设计文档 §4/§7）：业务码分流、事件字段扩展、SSE finish_reason 识别、跨模型 fallback、主动节流；另有 409 白名单**暂缓**（端点实测未出现、语义未知，与中立性无关）与配额耗尽的**不重试分流**不做（无法识别厂商码，照常走满 5 次重试后 Failed）

### 59. write_file 大内容 JSON 参数绑定失败（2026-12-15 元培报告；根因实证 + 修复完成 2026-12-21，待元培实弹验收）

**根因（2026-12-21 实弹钉死，探针直证）**：glm-5.3-flash 单响应输出预算 4096 tokens，大 content（135KB 探针，需 ~34K tokens）在 tool call arguments delta 中途被 `finish_reason=max_tokens` 掐断 → 残缺 JSON 流经三家 adapter 公共汇点 `LlmStream.FinalizePendingToolCalls` 的静默 catch → 参数被替换 `{}` → 工具报 `Missing required parameter` → 模型重试同样大内容 → 循环挣扎。历史落盘对齐：`outputTokens=4096` 轮与 `write_file` 空 arguments 精确对应；37 次空参全部是大文件写、零次部分字段缺失。主现场 adapter 为 **Anthropic 兼容端点**（zhipu/glm-5.3-flash），非 OpenAI chat。

**修复（v2 无字段方案，pi-coder 两轮 review + 主流框架调研背书；详见 tool-args-and-file-serialization-design.md）**：
- [x] 消息级拦截：`FinishReason=MaxTokens` 且本轮有 tool calls → 全部拒绝（pi agent-loop 同款策略），逐调用伪造 tool_result 入历史（Anthropic tool_use/tool_result 配对硬约束）+ 合成 Start/End(IsError) 事件（防 live/回放不对称）；文案带预算注入（见前置引导条目）
- [x] 主汇点日志：`LlmStream.FinalizePendingToolCalls` catch 加 Warning（记录 args 长度，不再完全静默）；泵 EOF 兜底伪装 Complete 处加 Warning；logger 穿线 DefaultLlmClient → LlmStreamImpl
- [x] Registry 空参检测：`{}` + schema required 非空 → 指向"参数捕获失败、整体重发"的改良文案；无 required 工具（capture_screen）豁免
- [x] 前置引导：FileWriteTool.Description + core-instructions.txt 分段规则（压低发生率第一道防线）；拦截文案带预算注入（`BuildTruncatedToolCallMessage(request.MaxTokens)`：配置了 AgentConfig.MaxTokens 时告知真实预算让模型自己换算，未配置只说命中上限；静态 ~12KB 已移除——模型对自身 tokenizer 的感知比硬编码字节数准）
- [x] OpenAI 首 chunk 复合事件：name+arguments 同 chunk 不再丢参数（CompositeStreamEvent，Gemini 同款）
- [x] 同族问题 B（同文件编辑竞态）：执行器同文件分桶串行（BucketByFile）+ FileMutationGate 兜底 + write 后 RecordRead（write→edit 直通）——见设计文档 §2/§3 Phase 3
- [x] 单测 16 项新增（ToolArgsTruncationGuardTests + ParallelFileBucketTests）+ 全量 1382 全绿 + lint 双绿
- [x] 实弹验收：glm-5.3-flash 主现场全链路（2026-12-21）——大写入触发拦截（unparseable + rejecting 双 Warning 同秒）→ 模型按文案分段恢复成功；长恨歌 8.9KB 预算内一次成功 + read 后同轮并行两 edit 共存；同文件对抗测试通过

**明确不做**：MalformedArgumentsJson 字段方案（v1，协议面改动大、与消息级信号重合）；adapter 层四处非流式 catch 的日志穿线（低频，后果在主汇点可见，收尾统一评估）；EofFallback 拦截（带内不可区分，Warning 留痕代替）。

### 60. 会话 user_id 的 resume 自愈（2026-12-25 pi review 发现，随 fix/chat-session-userid 记档）

**背景**：chat 创建会话历史上不传 userId（fix/chat-session-userid 已修 create 路径；存量 NULL 行已在本机库一次性回填，运维脚本不入版本库）。pi review M2 指出残留窗口：resume 加载遗留 NULL 记录后不补写，而 `ChatSession.UpdateModelOverridesAsync` → `UpdateSessionAsync` 是全字段回写（SqliteSessionStore UPDATE 含 user_id 列）——未回填的机器上，遗留 NULL 会话 resume + `/model` 后继续 NULL；回填与运行中 chat 进程并发时，进程内陈旧的 NULL 记录会把回填值冲掉。run 侧 resume 同样不自愈（两通道共同现状）。

**候选方案**：resume 加载后 `record.UserId is null` 则补一行 targeted UPDATE（只回填 user_id 不整条覆盖），两通道对称；或仅在 chat 侧做。属演进项非缺陷，低优先。运维纪律：任何直接回填 user_id 的操作须在 insighta CLI 进程关闭后执行（避免运行中进程以陈旧内存记录回写冲掉回填值）。

### 61. SessionMemoryHook 触发节奏缺陷：节流竞态 / 失败静默重试 / 零可观测性（2026-12-25 实弹观察发现）

**背景**：真实 chat 会话约 30 个 Round 的只读长任务观察（读大文件 + 网络检索 + 周期性检查落盘），报告见 `memory/session-memory-hook-throttling-observation.md`。摘要的锚定增量本身工作良好（`TakeLast(10)` 避开了 hermes #42821 式 O(n²) 重提取），问题集中在触发节奏的边缘行为：

- [ ] **节流竞态**：`metadata.json` 在 LLM 摘要完成**之后**才落盘（`CreateOrUpdateMetadata` :245，晚于 :225 的 `UpdateAsync`），提取处于"LLM 调用中 / metadata 未落盘"阶段时后续 Round 读到 null/旧值，5 分钟节流失效——实测 **8 秒内两次完整摘要 LLM 调用**（04:27:51 / 04:27:59 UTC），后者覆盖前者。方向：提取启动即记录内存级"上次尝试时间"，落盘 `UpdatedAt` 仅作跨进程恢复兜底。
- [ ] **失败静默重试风暴**：失败有两个静默出口——后台 catch（:178-181，**全量兜底**：摘要调用、MEMORY.md 替换、metadata 写盘的异常统统只 `Debug.WriteLine`）与空摘要出口（:228，`Success=false` / 空白摘要直接结束），均不更新 `UpdatedAt` → 每个后续 Round End 重新触发提取，推定均到达 LLM 调用并再次失败——实测窗口过期后 2 分钟内 7+ 次提取尝试无一落盘、零告警（具体失败点无日志无法定位）。方向：失败接 `_logger`（Warning，含异常摘要）+ 指数退避（封顶 SummaryInterval）。
- [ ] **可观测性**：Skip 分支（:215）与失败分支（:180）均走 `Debug.WriteLine`（Release 不可见）；构造函数已注入 `ILogger` 但仅 `EnsureMemoryDir`（:133）在用。改结构化日志。
- [ ] **测试补齐**：`SessionMemoryHookTests` 现有 10 项均未覆盖节流与失败场景——补：并发触发只执行一次 LLM（竞态锁定）、失败退避、Skip 日志。
- [ ] **附带排查**（可另立待办）：观察期间当前 chat 进程未在 `~/.insighta/logs/` 创建任何日志文件（最新为当日 `_004`，早于进程启动约 20 分钟），会话行为无文件级痕迹，启动路径待查。

优先级：中——功能本身正常，缺陷在成本（重复 LLM 调用）与可观测性。

### 64. InboxCommand 命令面 i18n 迁移（Phase 1 评审 PI-Mi8）

- [ ] 将 InboxCommand 的命令说明、选项说明和用户可见错误迁移到 CliStrings/resx，沿用 CLI 中英文资源惯例。

### 61. HandoffInbox 全域扫描 rename 竞态（2026-12-18 Codex 评审发现，Phase 1 [P1]-Major）

- **现象**：`HasPublished` 发布前全域扫描只持有本次发布 ID 的锁；另一消费者可在「枚举到别的信封之后、`File.GetAttributes` 之前」正常移动该信封 → `FileNotFoundException` 打断发布或列表扫描。
- **修复方向**：改用枚举返回的属性（`FileSystemInfo`），或仅对「已消失条目」跳过 `FileNotFoundException`；权限 / 共享冲突等其他异常维持区分、不吞。位置：`HandoffInbox.cs` HasPublished 调用（:92）、HasPublished 定义（:320）、`RegularEntries` 枚举实现（:357，实际 `GetAttributes` 调用在 :362/:369）。关联 Phase 2 设计 §5.2 对账（`inbox-async-delegation-design.md`）。
- [ ] 用枚举属性替代二次 `GetAttributes`；`FileNotFoundException` 仅对目标条目已消失场景降级
- [ ] 并发 rename 注入测试：扫描期间移动无关信封，扫描不崩、结果正确

### 62. 无法解析租期的 claim 永久占容量（2026-12-18 Codex 评审发现，Phase 1 [P1]-Minor）

- **现象**：`IsQueued` 接受任何带合法 ID 与非空 `.claim-` 后缀的文件名，`IsExpired` 对解析失败返回 `false`——畸形 claim（无收据）既不会被接管、也不进坏信封隔离，却计入队列容量上限（32 封；4 是单次接收的处理上限，非容量），可累积挤占合法信封容量。
- **修复方向**：队列识别与租期判定共用同一文件名解析器；解析失败单列诊断 / 隔离状态（不计入容量或单独计数告警）。位置：`HandoffInbox.cs` 容量计数用点（:105）、接管判断（:193）、`IsExpired` 定义（:331）、`IsQueued` 定义（:338）。关联 Phase 2 设计 §4.1 租期复用。
- [ ] 共用解析器 + 畸形 claim 隔离态
- [ ] 畸形 claim 不占容量 / 可诊断测试

### 63. usage 落库丢行追踪——手动停会话的 turn 无痕迹（2026-12-23 实弹发现）

- **现象**：`insighta usage` 实弹对账时发现 turn 数对不上（预期 2 行实际 1 行）：元培手动停止会话一次，被停的 turn 没有落库——turn-end hook 未走完，fire-and-forget 写入随进程终止，且**事后无从发现**（不知道丢了哪些轮、丢了多少 token）。usage-statistics-design.md §D7 的「进程硬杀丢行」已知限制在真实使用中升级为痛点：手动停是高频操作（等烦了/问错了都停），静默丢数对「用量统计」的可信度伤害大。
- **方案 A（round 粒度落行，推荐）**：每次 LLM 调用返回后立即写一行（不再等 turn-end），`token_usages` 加 `turn_id`/`round_index`/`status`(running|completed|aborted) 列。手动停时已完成 round 全在库，丢行窗口缩至「响应未返回的那一次调用」（usage 本地无从知晓，理论极限）；token 统计更精确（每行 = 一次真实调用），SUM 类聚合天然兼容；代价：schema 加列 + turns 语义微调，查询侧 SQL 基本不动。
- **方案 B（in_progress 占位行）**：turn 开始先落一行 status=in_progress，结束时更新终态。可精确追踪被中断的 turn（崩溃后留痕），但不记录被停轮的 token 数（仍丢消耗，只是可追踪）。代价小。
- **方案 C = A + B**。
- **节奏（2026-12-23 与元培对齐）**：先合并 `feat/usage-statistics` 分支（6 commit，v8 契约，实弹已验证），本条作为新需求**开新分支**实施（schema 变更不混入即将合并的分支）。
- [ ] 元培拍板方案 A/B/C
- [ ] 开分支实施 + store 迁移（现有行回填 turn_id 或兼容 NULL）+ 查询语义核对

### 65. chat inbox A/B 消费（f203267）测试缺口（2026-12-29 review Nit 提出）
- **现状**：chat resume 真注入（reconcileOnly: false）与 turn 边界扫描（ChatApplication 两处接线）无测试保护——现有全量绿只能证明没改坏旧行为，接线点未来重构可能静默丢失。run resume 注入同样只有实弹没有自动化锁。
- **建议**：Cli.Tests 补集成测试（临时目录根 + HandoffInbox 形态）：resume 注入落盘断言、turn 边界扫描后 GetLlmHistoryAsync 含注入消息断言、receipt 对账不重复注入断言；可参考 RunProtocolTests 锁实弹路径的先例。
- 来源：inbox-cli-command-design.md review（f95284a304c1 Nit N5）。


## 当前优先级

已完成（近期）：**Memory P5 项目内化（2026-12-03/04，一天半）**——save_memory 去 project 参数、宿主经 AgentCreationOptions→ToolExecutionContext 注入 ProjectId/ProjectName、绑定决策在 SaveMemoryAsync 分类后做、get_user_profile 纯 user 维度、tags 中文原样落库、legacy project 列下线（手动脚本 tools/migrate-drop-legacy-project-column.py）；pi 三路 review 4 Major 全修（ApplyProfile 继承、绑定时序、孤儿行清理、get_user_profile 去参），实弹三链路（写入/召回/更新）验收过；详见 memory-system-design.md §16 与提交 87d3f1c/a8fdf76。**会话索引 SQLite 化（2026-12-03/04，P1-P5 全部完成，2026-12-07 与元培确认收口）**——接口三分（ISessionStore/IMessageStore/ISessionDirectoryProvider）+ SessionManager 窄门面、SqliteSessionStore/SqliteProjectStore（insighta.db，手写 Microsoft.Data.Sqlite，SqlSugar 移除）、Storage.Migrator 实弹迁 596 会话 + 28 projects、CLI 装配切换（run PONG 落 SQLite / list 对账 / resume 迁移前 fail-fast）；P5 由 Memory 项目内化覆盖（模型零感知 + 宿主注入，实现强于原验收标准「不一致覆盖提示」）；desktop sessions list/rename/delete 回归元培人工验证通过（2026-12-07）；后续收尾提交：8dac2ed storage 命名空间重组、3c5c19e UserId 经 ToolExecutionContext 注入、a6cc76e pi 会话目录改名 pi_sessions；设计见 session-storage-sqlite-design.md。更早：stop 判定 Step 1 + AgentFactory 通道无关化合入并完成自主实弹验证（2026-11-27）；#49 chat ask_user 卡住闭环；#38 sessions delete 文件锁（b280d2）；#51 run 进程健壮性（2026-12-01，三轮 review）。

1. Subagent 权限补齐（#34 S2）：per-agent deny patterns + 拒绝原因枚举化 + `insighta subagents` 命令面查漏；审批透传 run 侧 + chat 侧均已落地（#41），剩余为 #34 S2 本体与 run 级集成测试。
2. Subagent 审批透传后续（#41）：chat 侧 Passthrough 已完成（2026-12-02，2465fb4，见 #41 明细）；剩 run 级自动化集成测试（RunProtocolTests 锁实弹路径，可将 2026-11-27 验证 driver `D:\test\verify-20261127\driver.py` 沉淀为测试资产）；config 命令面（元培手动）。desktop source 身份展示已完成（见 #41 明细）。
3. **run 进程健壮性（#51 + run 取消传播，同族合并）——已完成（2026-12-01）**：① stdout broken pipe：`RunJsonlWriter.HostLost` 事件（幂等、持写锁同步触发）+ `RunApplication` linked CTS 三源合一（外部取消 + HostLost + stdin EOF）；② stdin EOF/异常即取消整个 run（不再只 deny 挂起权限）；`IpcPermissionHook` / `IpcAskChannel` 挂起等待观察 runToken，取消立即 fail-closed（Deny / UnansweredNote）不等 10 分钟超时；`StdioSubagentChannel` 构造捕获 runToken 透传；主代理审批经 `context.CancellationToken`（= loop token）直连；OCE/IOException(cancelled) 收尾统一 130/run.cancelled 契约，完成帧 best-effort 不掩蔽退出码；pending 字典写入失败孤儿清理（pi review N2）。双 review：pi-coder 一轮 3 Major（broken-pipe 契约归 130、stdin reader CTS dispose 竞态 TryCancel+token 快照、主代理审批接 runToken）全修复；codex exec review 二轮零 findings（穷举式排查全部自我排除，含 UTF-8/GBK 控制台显示误判）。单测 +5（HostLost 触发/幂等/正常不触发/IOException 分支/取消立即 Deny），全量 1173 绿 + lint 绿。实弹（`D:\test\verify-20261127\verify51_a.py` / `verify51_b.py`）：场景 A 管道关闭 5-9s 自退（修复前挂死）、场景 B stdin EOF 0.5s exit 130。**实弹经验：验证「管道断开自退」类行为时任务必须产生持续 stdout 流量——含 write_file 的任务会卡审批挂起，没有流式写入，误判 FAIL；改纯文本任务即 PASS。** claude code review（第三轮）：#1 已修（HostLost 订阅由裸 `runCts.Cancel` 改 TryCancel lambda，防 dispose 竞态 ODE 替换原 IOException）；#2 记档——stdin EOF 即取消整个 run 是有意契约，宿主必须在 run 期间保持 stdin 打开（desktop 符合），协议文档正式化时写明；#3 不采纳（IsHostLost 精确判据收益不抵成本：该 catch 路径 runToken 必已取消，exit 语义对已死宿主无观测差异）；#4 核实 3 参 AskAsync 旧重载仅测试在用，生产两处均带 token。
4. Stop Decision：Step 1（Soft 档，2026-11-27 实弹全过）+ Step 2 Hard 档（裸 run/FullAccess + MaxStopHookBlocks + `StopCheckGaveUp`，b8946f7 已合入主线，2026-12-01 实弹 verify-stop-hard.py 5/5）均已完成；**max-rounds 收尾 prompt 定稿不走注入管线**（2026-12-14，元培拍板：收尾是"最终请求"而非机制注入，与 SystemInjection 语义相反，永久保持裸 FromUser，见 stop-decision-design.md §4.10 定稿记录）。剩 desktop 消费 `Result.Reason`（「继续跑？」弹窗数据源已就绪，desktop 侧待接）。#52 TodoStopPolicy 判据可被模型全表替换架空——先挂账观察真实频率，见 #52。
5. CLI 命令面与健壮性：#40 根 --help（2026-11-18 已修，当时清单未同步）、#29 chat 管道 stdin crash（2026-11-30 已修）、#53 StopDecision 换行符统一（2026-11-30 已修）均闭环；剩 #54 空会话目录惰性创建时机排查（低优先，chat crash 残留来源已实证）。#35 遗留 BOM 读取加固已于 #48 ReadAllBytesSafe 落地（2026-11-27 核实闭环）。
6. 运行时用量：区分流式模型未返回 token usage 与真实的 0，并继续推进 #16 的用户、会话与模型用量审计设计。
7. 可观测性：补充 Agent Dashboard 的 Turn 指标与 Jaeger Trace Drilldown；context compaction、每 Turn 工具链长度、AskUser 频率仅在确认语义后新增低基数指标。
8. Memory 自动注入校准：基于已记录的候选与入选/淘汰原因，根据真实会话调整门槛与身份查询兜底策略；#57 P5 收尾低优先项（迁移脚本加固、EnsureSchema 顺序、Layer-4 计数、Migrator user_id 空串召回）。
9. Hook：明确取消/中止场景的 Agent 事件契约。

Agent 服务生命周期已完成当前阶段决策：私有 Provider 支持 Singleton/Transient，不支持 Scoped；见 `architecture/agent-service-lifetime.md`。
