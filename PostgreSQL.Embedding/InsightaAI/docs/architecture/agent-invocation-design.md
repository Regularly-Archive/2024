# Subagents 与 Invocation 设计

## 目标

`Invocation` 表示一次边界明确、可取消、可审计的子 Agent 工作单元。它服务于两类需求：

- 命名的长期 Subagent，例如 Explorer；定义可以来自全局 `~/.insighta/subagents/{id}/`，也可以来自数据库或服务端。
- 临时的 DAG 工作单元；定义由编排计划内联提供，任务完成后不必持久化。

两类需求共享同一份 `SubagentDefinition`。是否持久化是 Definition 的来源和 Catalog 的责任，不是模型类型本身的属性。

## 分层与依赖

```text
InsightaAI.LLM
      ↑
InsightaAI.Agent                 单 Agent 运行时
      ↑
InsightaAI.Agents.Subagents      定义、调用契约、目录、adapter、dispatcher
      ↑
InsightaAI.Agents.Orchestrator   DAG / Team
      ↑
CLI / Desktop / Web / Server     组合根与宿主 adapter
```

`InsightaAI.Agent` 保持单 Agent：不包含 Subagent、Catalog 或编排依赖。`InsightaAI.Agents.Subagents` 是无宿主契约包，既不引用 CLI，也不引用 Agent 运行时。Orchestrator 只依赖 dispatcher，不能直接构造 `Agent`。

## 通用模型

`SubagentDefinition` 是来源无关的抽象，只有稳定身份、显示名、描述和 `AdapterKey`。`InsightaSubagentDefinition` 是当前唯一落地的实现，包含模型、指令、预算和工具白名单。

`SubagentInvocationRequest` 包含已解析的 Definition、任务输入、用户/会话/父调用关联和可选的进一步工具收紧。它不携带 `AgentConfig`、`AgentResult` 或父会话全文。父子会话是两条独立历史线；`ParentSessionId` / `ParentInvocationId` 只用于导航、审计和保留策略。

`SubagentInvocationResult` 是宿主无关结果：状态、输出、错误、InvocationId 与宿主可选的 SessionId。它不伪造 token usage，也不泄漏特定 Agent 运行时对象。

## 调度与适配

`ISubagentAdapter` 声明可处理的 Definition 类型，并执行调用；`SubagentDispatcher` 必须路由到恰好一个 adapter，缺失或歧义都明确失败。

第一期仅实现 CLI 的 `CliInsightaSubagentAdapter`：

1. 验证宿主已提供的 user ID；
2. 创建或恢复独立子会话，并只加载该子会话历史；
3. 将 `InsightaSubagentDefinition` 映射为内部 `AgentConfig`；
4. 以 Definition 工具白名单为上限，并和请求级白名单求交集；
5. 由既有 `AgentFactory` 装配 Skill、MCP、Hook、安全策略、Telemetry 和 Memory；
6. 运行并释放子 Agent，再映射为通用结果。

`AgentConfig` 只在第 3 步存在。CLI 仍保留 user ID、工作目录和 deny rule 的最终决定权，Definition 不能扩大这些权限。

`InsightaSubagentCapabilities` 是 Definition 的声明式工具组请求；当前提供 Skill、MCP 与 Memory 三组。CLI 将未请求、或宿主当前不可用的工具组写入子 Agent 的 `AgentConfig.ExcludedToolNames`，Definition 因而只能收紧工具、不能扩权。SkillRegistry、McpRegistry、MemoryManager 与默认记忆行为始终保留在 Agent 私有 DI 中；`ToolRegistry` 负责同时隐藏和拒绝被排除工具。Skill/MCP 的动态 Prompt 区块以相应工具实际可用为条件，避免提示模型调用已排除的工具。CLI 还会根据最终排除组在 Layer 3 追加 Runtime constraints，明确覆盖 Layer 1 的通用 Skill/MCP 指引；这不是 descriptor 的静态文本。项目 `AGENTS.md` 不属于工具权限，改由 Definition 顶层 `includeProjectInstructions` 单独控制；当前三个预置子 Agent 均显式启用。

## 工具权限

Subagent 使用静态预授权，而不是交互式确认：Definition 的工具白名单先与宿主允许范围、再与调用级限制求交集，未注册的工具不可调用。`CliInsightaSubagentAdapter` 创建 Agent 时显式关闭 `ToolPermissionHook`；这表示子 Agent 没有确认能力，不表示它获得自动同意或无限权限。

主 Agent 通过核心 `delegate` 工具调用宿主提供的 `IAgentDelegationHandler`。CLI handler 将 `agent_id` 和有界 `task` 解析到本地 Catalog，并由宿主填充 user ID、父 session 和父 tool-call ID；子 Agent 工具白名单不含 `delegate`，因此第一期最大委派深度为 1。`delegate` 声明 `PreferPersistence`：完整结果先经父 Agent 的 `ToolResultProcessor` 脱敏并作为父会话 artifact 落盘，随后只将 preview 与 artifact 引用投影给主 Agent；不在 host bridge 进行字符截断。

`SecurityPolicyHook` 对主 Agent 和 Subagent 都必须注册。deny list、敏感路径等强制规则仍在每次工具调用前执行，且不能被预授权、AllowAlways 或 Definition 覆盖。高风险工具默认不进入 Subagent 白名单；若未来需要开放，应先提供更细粒度的受限工具或策略，而非继承主 Agent 的完整工具集。

## 工具执行模型

子 Agent 强制使用并行工具执行（`ParallelToolExecution = true`），不继承主 Agent 的串行设置。主 Agent 默认串行是 UI 约束：Spectre `Live` 不能与 `SelectionPrompt` 并行拥有终端，串行消费边界保证权限确认块不被前一个工具的最终结果混入（见 `tools/tool-progress-reporting-design.md`）。子 Agent 没有交互式 UI，不存在该约束；相反，调研类任务一轮内常有多个相互独立的查询，串行执行会白白放大延迟。

实现上，`AgentFactory` 在 `ApplyProfile` 返回后强制写入 `ParallelToolExecution = true`，以 `EnableInteractiveToolPermission == false` 为判断信号——子 Agent 静态预授权（无交互确认）是长期目标而非临时状态，该信号稳定。强制值在 profile 应用之后写入，避免被 `ApplyProfile` 的 `with` 表达式覆盖。该策略在 `AgentConfig` 层生效，`ToolCallExecutor` 的并行分支语义不变。

2026-08-27 以真实委派验证：researcher 子 Agent 在单轮内并发发起 3 个独立 `web_search`，启动间隔 6ms、完成时间错开，确认为并发执行而非配置推断。

## Catalog 与本地定义

`ISubagentCatalog` 只提供按 ID 查询和枚举命名 Definition；`ISubagentDefinitionStore` 在其上提供创建、更新和删除。二者均不规定存储形式。CLI 当前由 `LocalSubagentDefinitionStore` 实现全局 JSON 存储；未来数据库、远程或组合来源可以实现同一 CRUD 契约，命令层不依赖文件系统。

CLI 已提供 `LocalSubagentDefinitionStore`，默认使用全局 `~/.insighta/subagents/{id}/subagent.json`。Subagent 是可复用的独立工作流程，不绑定某一个项目或工作目录。descriptor 的 `id` 必须与目录名一致，避免路径混淆；找不到根目录时视为没有本地定义。仓库内的 `reviewer`、`explorer`、`planner` 是预置模板，安装/初始化流程负责将其提供到全局目录。

`insighta subagents` 是 Store 的首个 CLI 消费方：`list` 枚举全局定义，`init` 非覆盖式地安装预置模板，`create` 创建轻量的本地 Definition，`remove` 在确认后删除，`validate` 校验 Definition 与当前 CLI 模型配置的兼容性。命令层只依赖 `ISubagentDefinitionStore`，不包含 JSON 路径或文件系统操作。

Subagent 契约、dispatcher 与本地 catalog 的单元测试位于独立项目 `tests/InsightaAI.Agents.Subagents.Tests/`；Orchestrator 如何委派 Subagent 的测试仍归属 `InsightaAI.Agents.Orchestrator.Tests`。

## 外部 Agent 边界

外部 Codex、Claude Code 等暂不实现。未来可新增新的 Definition 子类和 adapter；外部系统自己的工具、Skill、MCP 与会话协议由其 adapter 负责，Insighta 不假设能够注入或管理它们。

目前不为 Codex 非交互式调用设计命令行参数、进程模型或会话恢复协议。先以内部 Subagent 验证会话隔离、受控能力和编排调用，避免把未确认的外部约束固化到公共契约中。

## 子会话格式不兼容与消费规则

不同 adapter 持久化的子会话文件**格式互不兼容**，这不是待修复的缺陷，而是各引擎自有协议的外在事实。调用方与宿主必须按来源区分消费方式，不要试图统一成单一「会话引用」抽象。

### 实证对比（2026-11-10）

`InsightaJsonlAdapter` 的 `messages.jsonl` 与 `CliPiSubagentAdapter` 的 pi 会话文件结构完全不同：

| 维度 | Insighta `messages.jsonl` | pi `*.jsonl` |
|------|--------------------------|--------------|
| 行语义 | 线性对话记录 | 事件流，按 `type` 判别（`session`、`model_change`、`thinking_level_change`、`message`…） |
| 消息位置 | 顶层平铺 `{id, role, content, tool_call_id, tool_name, created_at}` | 嵌套于 `{"type":"message","message":{...}}` |
| 结构信息 | 无 | 每行 `id` + `parentId` 构成可分支树，附 `cwd`、`provider`、`modelId`、`thinkingLevel` |

把 pi 文件交给 Insighta 的 `JsonlMessageStorage` 解析会失败：首行 `{"type":"session",...}` 不含 `role`/`content`，无法投影为消息。反之亦然。

### 消费规则

`SubagentInvocationResult` 用两个独立字段表达两种来源，二者可同时为 null（无持久化会话的 adapter）：

- **`SessionId`** — Insighta 子会话的裸 UUID。宿主可据此走自身的会话回放管道（`messages.jsonl` → 宿主投影），是唯一支持完整回放的路径。
- **`SessionReference`** — 可打开的绝对路径，语义是「调用方 Agent 能回读的原始历史」，通过结果脚注 `[subagent session: <path>]` 暴露给 LLM。它**不承诺**目标文件能被宿主解析成结构化消息。

宿主据此分流：存在 `SessionId` 时可提供会话检视；只有 `SessionReference` 时，最多提供「打开原始文件」入口，不得送入结构化回放管道。统一抽象会掩盖格式差异，导致空卡片或解析异常。

### Metadata 投影要求

事件与元数据契约必须同时携带两种来源身份（各自可为 null），由消费端自行判断可用能力：

```
subagent.childSessionId    // 对应 SessionId，可回放
subagent.sessionReference  // 对应 SessionReference，仅可打开
```

核心层只负责如实传递键值，不解释其语义；键名常量的归属见 `SubagentResultMetadataKeys`（契约层，待实现）。

## 实时状态通道与 Details 持久化（2026-11-16 设计定稿）

> 实施依据：desktop 交接文档 `InsightaAI.Agent.Desktop/docs/subagent-live-status-handoff.md`（§3 线上契约为唯一事实源）。
> 本节记录主库侧设计决策与交叉验证结论；desktop 侧配套（§5）另库另 PR。

### 通道选择：不加专用事件

子代理实时状态快照走**现有** `AgentToolProgressEvent`，载荷为 `ToolProgressUpdate.Details`（object?，新增可选字段）。不新增 `SubagentProgressUpdatedEvent` 专用事件。理由：

1. progress 是 UI-only 旁路通道，`AgentToolProgressEvent` 已是唯一出口；专用事件等于同一通道开第二条路，消费端分流无收益。
2. core 不感知 subagent 领域——`ToolProgressUpdate.Details` 是通用载荷槽，`SubagentToolResultDetails`（core 已有类型）作为内容填入，分层不变。
3. 单路（CLI handler）与 batch（core BatchDelegateTool）发射点不同，但消费端不应关心发射点；统一出口共用脱敏/节流纪律。
4. 未来其它工具（bash、todo）上报结构化 progress 天然复用，专用事件是死路。

`SubagentProgressUpdate`（CLI adapter 领域类型）按需加结构化字段（SessionFile/ChildSessionId/Status），`ParentToolProgressReporter` 桥接时透传为 `ToolProgressUpdate.Details`。batch 的 `PrefixedProgressReporter` 文本前缀保留给终端 Output 流；结构化快照不加前缀（agent 字段已标识）。

### 快照语义（与 handoff §3.4 对齐）

- 全量、定序：每次发射携带全部槽位、按请求顺序；消费端按位置匹配。
- 发射时机：建槽 → 每路开跑 → sessionFile/childSessionId 就绪回填 → 每路终态。
- 节流：仅 tokens 变化 ≥1s 节流；状态迁移不节流。
- 单路 delegate = 单元素数组，语义与 batch 一致。
- progress 不落盘、不进模型上下文；终态 details 走 end 事件 + 落盘双出口。
- 脱敏：Details 经 `ToolCallProgressReporter` 既有 redactor 同等策略处理。

### Details 持久化：挂在 Message 上，生命周期随消息

**决策（元培 2026-11-16 拍板）：** `Message` 新增 `Details`（object?）属性，与 `ToolResultState` 同族——非 Content 属性，不参与 LLM 请求序列化。Details 生命周期 = Message 生命周期：消息保留则 Details 保留，消息被压缩丢弃/替代则 Details 随之销毁。不做独立持久化保障。

**为何不在 ToolResultBlock（ContentBlock）上：** `ToolResultBlock` 是 LLM 上下文块，加 Details 会破坏类型隔离（编译期就不可能进 LLM 的保证）。Message 层已有 `ToolResultState` 先例，Details 走同一路线。

**落盘链路：**

```
AgentLoop 落盘：result.Result.Details → Message.Details
  → OnMessageAddedAsync → msg.ToMessageRecord()
    → ToolResultContent.Details（[JsonPropertyName("details")]，WhenWritingNull）
      → messages.jsonl tool_result 块

压缩写回：Agent.cs AgentContextCompactedEvent 分支
  → ClearMessagesAsync + 逐条 msg.ToMessageRecord()
    → Message.Details 若仍在（with/原引用保留）则写入；若消息已丢弃则不存在
```

**读取链路：**

```
messages.jsonl → ToolResultContent.Details
  → MessageConverters.ToLlmMessage：读回 Message.Details（不进 Content）
    → LLM 适配器只序列化 Role + Content → Details 不参与请求
  → desktop 回放：直读 messages.jsonl tool_result 块的 details 字段
```

ToLlmMessage 读回 Message.Details 的理由：resume 后内存 Message 带 Details，MicroCompact `with` 保留它，压缩写回时不丢。不读回则 resume + 压缩后 Details 消失——MicroCompact 降级场景消息还在，Details 丢了反而不一致。

### 压缩交互验证（三策略全核，2026-11-16）

| 策略 | 保留消息方式 | Details 命运 |
|---|---|---|
| MicroCompact | `toolResultMessage with { Content=…, ToolResultState=… }` | `with` 自动保留 Details ✓ |
| SessionMemoryCompact | `AddRange(recentMessages)` — 原 Message 引用 | 保留消息 Details 在 ✓；旧消息丢弃 → 销毁 ✓ |
| TraditionalCompact | 同上原引用；旧消息经摘要替代 | 保留消息 Details 在 ✓；被替代消息 Details 销毁 ✓ |

关键：SessionMemory/Traditional 的 `recentMessages` 是原对象引用（`Skip().ToList()` 只复制列表壳），不是 `with` 新建——Details 天然跟着对象走。`StripImages` 只作用于 oldMessages（摘要输入），不影响最终输出。

**压缩写回是既有设计**（Agent.cs:750-760）：压缩后 ClearMessages + 重写，messages.jsonl 不再是原始完整历史而是压缩后历史。Details 随消息同命运，不特殊对待。

### LLM 隔离三道保证

1. **Details 不在 Content 里**：`Message.Details` 是独立属性，`Content`（ContentBlock[]）不含它。
2. **适配器显式字段构造**：OpenAI/Anthropic/Gemini 序列化只取 Role + Content，不序列化整个 Message 对象。
3. **ToLlmMessage 不进 Content**：存储→上下文方向，`ToolResultContent.Details` 读回 `Message.Details` 但不放入 `ToolResultBlock`。

### 序列化纪律

- `ToolResultContent.Details`：`[JsonPropertyName("details")]` + `[JsonIgnore(Condition = WhenWritingNull)]`——其它工具 null 不写字段，messages.jsonl 逐字节不变。
- `SubagentToolResultDetails` / `SubagentRunDetail`：所有字段加显式 `[JsonPropertyName("…")]` camelCase 命名。原因：存储通道（JsonlMessageStorage.JsonOptions）无 camelCase policy，靠显式命名；事件通道（RunJsonlWriter）有 camelCase policy——显式名优先于 policy，两通道形状统一。
- 旧数据兼容：无 details 字段 → 反序列化默认 null。

### 影响面锁定

- 填充方只有 delegate/delegate_batch；其它工具 `ToolResult.Details` 恒 null → 存储/事件/压缩/LLM 零变化。
- `ToolProgressUpdate.Details` 是通用可选字段，其它工具不填则 null，终端渲染/事件消费无感。
- 压缩策略无需任何适配（with/原引用天然保留）。

### Desktop 消费链路核对（2026-11-16 交叉验证）

`agentToolProgress` 当前被 desktop event-mapper 完全丢弃（default 分支零产出，event-mapper.ts:335）。升级后的消费分两层：

- **event-mapper**：按 `progress.details` 是否存在过滤（结构检测），**不判工具名**。存在 → 映射 `tool_execution_update`（`partialResult.details`）；纯文本（bash 逐行输出、web_search 结果行等，只填 Text 不填 Details）→ 本次维持丢弃（工具输出流式展示为独立后续项，见 TODO #19）。只有 delegate/delegate_batch 的槽位快照发射器填 Details，天然过滤。
- **reducer start**：**需要判工具名**（`delegate` / `delegate_batch`），从 arguments 解析槽位数建占位、设 `subagentByToolCallId[toolCallId]` placement。当前只认 `subagent`（reducer.ts:372），§5 改为认 delegate 族。
- **reducer update**：不判工具名，靠 placement 门控。有 placement → `extractSubagentRuns` → 逐槽全量替换；无 placement → 通用工具输出，不建卡片。即使 mapper 误映非委派工具的 details，reducer 也安全忽略。

### 交叉验证发现（desktop §5 范围，主库不动）

desktop `extractSubagentRuns`（shared/src/subagent.ts）当前字段形状与 C# 序列化不匹配：
- artifactsDir：extractor 读顶层 `d.artifacts.dir`（pi 风格），C# 序列化为顶层 `artifactsDir` 字符串 + 条目级 `artifactsDir`——对不上。
- tokens：extractor 取值链 `usage.totalTokens.tokens` / `usage.tokens` / `usage.input+output`，C# `TokenUsage` 序列化为 `inputTokens`/`outputTokens`/`totalTokens`（数字）——全落空。
- 不读 `childSessionId`、不读显式 `status`、不读 `index`。

这些属于 desktop §5 重写范围（extractor 按 §3 新契约升级）。主库保持 `TokenUsage` 原样序列化（单一事实源），desktop 重写时按 `usage.totalTokens` 数字口径取。

### 后续方向

当前 Details 随 Message 生命周期是务实折中。根治方案是 Session 重设计为时间流（event-sourcing / append-only 事件流，上下文是投影）——类似 DeepSeek Harness 的设计：存储与上下文彻底分离，压缩只影响投影不影响存储，Details 作为事件事实永久保留。该重设计不在本次范围，待后续独立评估。

## 后续顺序

1. 再根据真实的外部 Agent 协议评估 adapter。
2. 在 Orchestrator 中消费临时 `SubagentDefinition`，验证 DAG 场景无需落盘的边界。
