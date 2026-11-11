# Todo 工具设计：DSH 参照、存储边界与 InsightaAI 方案（v2.7）

> 状态：**已定稿 v2.6**（2026-11-11）。路线 D+ 为 #35 实施依据；待办同步见 [TODO.md #35](../TODO.md)。
> 现有定稿见 [TODO.md #35](../TODO.md)。
> v1 曾提出"专用 TodoUpdatedEvent + 事件落盘"方案，经与元培讨论发现**前提不成立**（Insighta 会话存储只有 Message，事件不落盘），本版基于已确认的存储现状全面重写。
> v2.1 加入**代码实证节（§2.4-2.5）**：两路只读子代理核查了存储/压缩/run 协议/Metadata/回放的实现，替换了此前基于推断的论断，并修正了路线 A/B 的可行性评估。
> v2.2 加入**路线 D（事件不落盘 + todos.json 状态文件）**：由元培提出，重新划分为"状态覆盖"（D）与"append log"（C）两种不同方案，D 进入正式对比。
> v2.3 加入**路线 D+（每轮 todo 摘要注入 System Prompt）**：补上路线 D 的"模型只读视图"缺失，免去 getTodo 工具；D+ 成为主推方案。
> v2.4 修订（评审收口）：修复章节编号冲突（两个 §3.4）；重写 §3.4.5 prefix cache 机制（System Prompt 变化打穿其后全部前缀，天然缓解是 Turn 内快照冻结，与 Memory 注入同构）；合并 §4 两条时序纪律为一条完整顺序链；修正对比表 A 行模型可见性；路线 D 裸版补 Anchored Summary；明确 messageId 来源与无锁 last-writer-wins 语义；写入侧加宽松条目上限。四项拍板落定：回放无中间态（选 D+）、cache 同 Memory 量级可接受、Index 加、getTodo 不做。
> v2.5 加入**五方外部对照（§6）**：Claude Code / Codex / Gemini CLI / pi / Amp / Cursor 调研（四路子代理直读官方源码与文档），印证 D+ 主推、补充三条工具描述约束与一条演进警示。
> v2.6 加入**后续特性架构适配（§7）**：subagent / goal 在现架构上的适配评估（均为"状态文件 + 注入"模式的第二/三个应用）、状态文件基座抽象建议、"用 tool event 承载 todo"的形态分析存档、L3 Orchestrator 为"事件即权威层"演进的触发点。
> v2.7 §6.4 补充**Agno 调研（第六方）**：session_state 插值是 D+ 的 Python 版生产先例；Team 协调成本为 delegate 优先背书；性能宣传争议与 API 残留为反面教材。
> v2.8（2026-11-11）桌面验收实证后补**主动性引导**：T2 四态验收会话暴露"空清单冷启动无锚点，agent 直到用户提醒才建清单"——TodoTool description 加 When to Use 段（任务先建清单 / 状态即写 / 新工作先入清单），core-instructions.txt 加 "Task List Management" 章节（Layer 1 框架契约，`todo_write` 可用性条件化措辞，子代理经 Exclude 不受影响）；§6.2 补第 7 条。
> v2.9（2026-11-11）**TodoStatus 线上序列化修复**：run JSONL 的 `JsonSerializerDefaults.Web` 选项内注册全局 `JsonStringEnumConverter(CamelCase)`，TodoStatus 实际输出 camelCase（`inProgress`），desktop extractTodos 严格校验下静默丢 in_progress 行。修复 = `TodoStatusJsonConverter`（无 attribute，委托 `TodoStatusWire`）**先于** JsonStringEnumConverter 注册——options 列表内先注册者先认领（类型级 attribute 实测未生效于 run 序列化路径，.NET 9 根因待查，代码注释留开放问题）；`RunProtocolTests` 走真实 RunJsonlWriter 锁死三态 snake_case。desktop 侧曾以宽松归一兜底（`821c1f2`），CLI 修复落地后收回严格契约（desktop `d765add`）——事件流严格校验让协议漂移在开发期暴露，文件直读路径（session-todos.ts）保留宽容解析（文件可被手工编辑/旧内核写入）。
> DSH 参照材料来自 https://github.com/deepseek-ai/deepseek-harness/tree/master/packages/todo （源码解码副本曾存于工作区 `.tmp-dsh-todo/`）。

## 1. DSH 的分层模型：Session / Message / Trace

理解 DSH 的 todo 设计，先要理解它的三层边界——todo 是检验这个边界的试金石。

### 1.1 三层的定义

| 层 | 本质 | 权威性 | 用途 |
|---|---|---|---|
| **Session** | append-only 事件流（`SessionEventMap`：`turn/start`、`todo/write`、工具调用、文本片段……） | **权威层**（source of truth），全量事实 | 崩溃恢复、回放、一切投影的来源 |
| **Message** | 从 session 事件流**推导出的投影**——发给 LLM 的上下文 | 可重算视图，不是独立存储 | LLM 请求构造 |
| **Trace** | OpenTelemetry span（延迟、token、耗时） | 旁路观测，丢失不影响正确性 | 诊断与性能分析 |

关键不变量：**message 是 session 的严格子集**——所有进入 message 的内容都源自 session 事件，反之 session 里有些事件（`todo/write`、生命周期事件）不进 message。这个单向包含关系是"resume/回放/压缩全可重算"的根基。

### 1.2 todo 在 DSH 里的位置

DSH todo 的全部实现只有两个源文件（`src/index.ts` + `src/types.ts`），要点：

**数据模型——刻意极简：**

```ts
interface TodoItem {
  content: string   // 短祈使句
  status: 'pending' | 'in_progress' | 'completed'
}
```

无 id、无 priority、无 activeForm。注释理由：整表替换、last-write-wins，条目不需要稳定身份。

**写入 = 会话事件：**

```ts
exec.agent.session.append('todo/write', { todos })
```

todo 快照是 session 事件流的一等公民，注释明言 "Log-only UI state; never derived history"——它进 session（权威层）、**不进 message 投影**（LLM 看不到历史清单，只有刚执行的工具结果统计行）、也不放 trace（trace 回答不了"当前清单是什么"）。

**投影 = 纯 fold：**

```ts
apply: (state, event) => {
  if (event.type === 'todo/write') return event.data.todos  // 整表替换
  if (event.type === 'turn/start') return null              // 新回合清空
  return state
}
```

`turn/start` 清空是 DSH 的产品语义：todo 是 **standing-plan（本轮工作计划）**，turn 过期即弃（turn/end 保留已完成勾选清单可见）。

**两层校验分工：**

- Schema 层：status enum + `additionalProperties: false`——落盘快照必须等于模型自认为写的内容，未知字段宁可在边界炸掉也不静默展平
- 代码层：trim 非空、内容去重；部署策略 `allowParallelInProgress: false` 时超过 1 个 `in_progress` 拒绝

**策略同时驱动校验与提示词**：`allowParallelInProgress` 决定工具 description 是"保持恰好一个 in_progress"还是"并行时可多个"——校验与指令同源。

**轻输出**：工具结果返回 `{todos, counts}`，render 一行统计（`Updated todo list: 3 pending, 1 in progress, 5 completed.`）。

**非 Agent 调用者拒绝**：无所属会话时报错，不静默 no-op。

### 1.3 用 todo 检验三层边界

| 问题 | 哪层回答 |
|---|---|
| 现在的清单是什么？（UI / resume） | **Session**——末条 `todo/write` 事件 |
| 模型看到的清单是什么？ | **Message 投影**——看不到清单本身（不进上下文），只有工具结果的统计行 |
| 这次 todo_write 花了几毫秒？ | **Trace**——tool span |

DSH 的 session 里，"LLM 消息"与"todo 事件"是同层公民，message 只是 session 的投影子集。

## 2. InsightaAI 的存储现状与差异

### 2.1 现状：messages.jsonl 同时扮演 session 和 message

Insighta 的会话持久化是 `JsonlMessageStorage` 的 `messages.jsonl`，存 **Message**（user / assistant / tool）。而 AgentEvent（`AgentToolEndEvent` 等）只是进程内 `IAsyncEnumerable<AgentEvent>` 的消费者流，**不落盘**——run JSONL 里的 agentEvent 透传是宿主侧记录，不是会话存储。

| | DSH | Insighta 现状 |
|---|---|---|
| 权威层 | session 事件流（全量，含非对话事件） | `messages.jsonl`（只有 Message） |
| 事件 | session 一等公民，落盘可重算 | 进程内广播，不落盘 |
| Message | session 的投影子集 | **既是权威层又是投影来源**（两层合流） |
| Trace | OTel 旁路 | OTel（`InsightaAI.Agent.Diagnostics`），同为旁路 |

### 2.2 这个差异对 todo 的含义

DSH 用 session 事件承载 todo 是因为它的权威层本来就是事件流；Insighta 的权威层只有 Message，所以"事件即持久化"的前提不成立——v1 方案（专用 `TodoUpdatedEvent` 落盘）需要先扩存储层，否则 resume 后事件即失。

#35 现有定稿选择"回放取最后一次工具结果"，正是正确地利用了 **tool message 本来就在存储里**这一事实——用已有持久化消掉新事件类型。定稿的存储直觉是对的；它的代价在投影层（见 §3 路线 A）。

**追问的延伸（session/message/trace 边界讨论的结论）**：DSH 的 message 是 session 的可推导子集（LLM 投影），trace 是旁路观测；todo 属于 session 层的事实、message 层的例外。Insighta 的 messages.jsonl 目前同时扮演 session 与 message 两层——权威层里没有"message 之外"的位置，这是 todo 方案分歧的根源。压缩视角的补充：todo 不需要被"压缩"——DSH 把它放在 LLM 投影 fold 之外，压缩问题在层内消失；Insighta 定稿的两条压缩特判（MicroCompact 保级 + 摘要保留原文）正是把 todo 放进投影输入层后必须打的补丁。

### 2.4 代码实证（2026-11-10 两路子代理核查）

以下论断均有代码行号支撑，替换了本文初稿中基于推断的内容。

**消息存储：**
- `messages.jsonl` 一行一个 `MessageRecord`（`JsonlMessageStorage.cs:243`），字段 id/role/content/tool_call_id/tool_name/tool_result_state/created_at（`StorageModels.cs:78-112`）。**没有消息类型枚举**——只有 Role（System/User/Assistant/ToolResult）+ ContentItem 多态（text/image/tool_call/tool_result/thinking）
- **JSONL 里没有任何 AgentEvent 记录**（Storage 目录零 AgentEvent 引用）；会话目录（messages.jsonl / memories/ / tool_results/ / permissions.json / pi/）**没有任何"事件"类文件**

**压缩链路的真实形态（修正初稿"降级是进程内易变态"的推断）：**
- MicroCompact 降级操作内存 `List<Message>`（`MicroCompactStrategy.cs:103-107`），**不写文件**；但降级状态**随消息落盘**——`ToolResultState.RetentionLevel`（Full=0/Preview=1/Placeholder=2/Removed=3）经 `MessageRecord.tool_result_state` 持久化，实盘 jsonl 可见 `"RetentionLevel":2` + 占位文本。resume 时 `ToLlmMessage` 直接继承该字段，"继承 + 按当前预算继续推进"，非全量重算
- 两个不对称：① Removed 级只在内存删消息，磁盘仍有原文，resume 后该消息重新出现可被再次降级；② **自动压缩的边界标记/摘要消息不落盘**（`messages.Clear(); AddRange` 仅内存，`SessionMemoryCompactStrategy.cs:96-97`），TraditionalCompact 的 LLM 摘要未落盘，resume 后投影丢失需重新触发/重新摘要。MEMORY.md + metadata.json 是例外（Hook 先落盘，压缩只读）
- **唯一落盘改写路径**：CLI 手动 `/compact` 回写——`session.ReplaceMessagesAsync` 清空后逐条重写 messages.jsonl（`ChatApplication.cs:495-501` → `ChatSession.cs:123-141`）。即 Insighta 的落盘**并非严格 append-only**，存在一条受控的整表重写路径

**run 协议与事件：**
- run JSONL **只写 stdout**（`RunApplication.cs:85`），无落盘文件，宿主（desktop）自管收集；resume 不读它。`agent.event` envelope 全量透传 12 种 AgentEvent（含 `agentLlmStream`）
- 即：**AgentEvent 是纯运行时广播 + 宿主传输层，持久化位置只有 messages.jsonl**

**ToolResult.Metadata：**
- 透传有保障：`ToolResultProcessor.cs:63,85` 只改 Content、Metadata 原样保留（测试锁定 `Assert.Same`）
- 但当前填充方仅 MCP（server 身份）、CLI 委派（token 统计）、MemoryManager 内部标记；唯一消费方是 OTel telemetry wrapper。**回放/desktop 无任何消费 Metadata 的现成代码**——路线 A 的"Metadata 识别"消费端要从零建（管道可用，消费缺位）

**desktop 回放：**
- 主仓库 CLI 无 messages/replay 子命令；回放唯一路径是 desktop 直读 messages.jsonl 投影（`agent-invocation-design.md:105` 明示"messages.jsonl → 宿主投影是唯一完整回放路径"）——todo 态若要进回放，**必须在 messages.jsonl 里**

### 2.5 实证后的架构判断

对照 §1.1 的 DSH 三层模型，Insighta 的真实分层是：

| DSH 概念 | Insighta 实证对应 |
|---|---|
| Session（权威事件流） | `messages.jsonl`——但只含 Message，非对话态无处安放 |
| Message（LLM 投影） | `ToLlmMessage` 内存投影——降级状态已落盘（RetentionLevel），resume 可继承 |
| 压缩 | 投影层操作（不落盘）+ RetentionLevel 标记落盘——**与 DSH"压缩在投影不在日志"同构**，且已做到"状态可继承" |
| 不可变性 | 基本成立（自动压缩不落盘），但 `/compact` 存在受控整表重写；Removed 级/摘要落盘有缺口 |

修正后的关键结论：**Insighta 的压缩模型其实已经相当接近 DSH**——压缩作用于投影、状态标记随权威层持久化。真正的缺口只有一个：**权威层（messages.jsonl）没有非对话态的位置**。todo 是这个缺口的第一个候选住客。

这对路线选择的影响：
- 路线 B（TodoSnapshot 消息）的可行性上调：RetentionLevel 先例证明"Message 上的结构化状态字段随 jsonl 持久化、resume 继承"已是既有模式，TodoSnapshot 顺着同一模式走即可；但需注意 Message 无类型枚举——要么扩 MessageRole，要么走 ContentItem 多态，需要一次小型类型评审
- 路线 A（Metadata）的管道已验证（透传不丢），但消费端零现成代码，"每端各自实现识别"的成本是真实的
- 无论 A/B，边界标记/摘要不落盘的既有缺口（resume 后压缩投影丢失）与 todo 正交，不阻塞本次决策

## 3. 路线对比（A / B / D / C）

### 3.1 路线 A：定稿原方案——工具结果即态（存储零改动）

todo 结果就是普通 tool message，回放取最后一次成功的 todo 工具结果。

**需修补的两个弱点**（定稿未覆盖）：

- **判据收敛到生产端**：`TodoTool` 的 `ToolResult.Metadata` 带 `kind: "todo"` + 序列化清单。回放端按 Metadata 识别，不再"猜哪条工具结果是 todo"、不从 Preview 文本抠 JSON——同时解决权限拒绝（Deny 结果无 Metadata 或带 status）与降级挖掘问题。管道可行性已实证：`ToolResultProcessor` 原样透传 Metadata（测试锁定）
- **MicroCompact 保级**（定稿原案保留）：todo 结果保持 Preview 级不降 Placeholder

**实证补充**：当前 Metadata 的唯一消费方是 OTel telemetry；回放/desktop 无现成识别代码，路线 A 的消费端要从零实现（每个宿主一份）。另注意：Metadata 不进 LLM 投影，路线 A 的模型可见性完全依赖工具结果**文本**含完整清单（"MicroCompact 保级"保的正是它）——若结果只 render 统计行，A 退化为与裸 D 相同的"模型读不到"。再注意 todo 结果若被 MicroCompact 降到 Removed，内存中消息消失、但磁盘原文仍在——回放判据读的是落盘数据，不受影响，但 desktop 回放与内存投影对"最后一次成功调用"的判定可能不一致（磁盘含所有历史，含被 Denied 的调用——Metadata 需带执行状态）。

**优点**：存储零改动，实施最快（T1 估 1.5 天）。
**代价（长期税）**：每个消费端各自实现 Metadata 识别 + 回放过滤；MicroCompact 特判永久存在；"UI 态"与"对话"在 message 层混居。

### 3.2 路线 B：TodoSnapshot 消息——权威层扩容（向 DSH 模型靠近一步）

在 Message 联合类型里加一种**非对话消息**：

```csharp
public record TodoSnapshotMessage(IReadOnlyList<TodoItem> Todos) : Message;
public record TodoItem(int Index, string Content, TodoStatus Status);
```

- `TodoTool` 成功后经 `AddMessageAsync` 写入一条快照消息（等待持久化，与现有时序纪律同源）
- 回放：`messages.OfType<TodoSnapshotMessage>().LastOrDefault()`——last-write-wins，零恢复逻辑
- **`ToLlmMessage` 投影跳过它**：清单态进权威层但不进 LLM 上下文——这正是 DSH"session 有、message 无"的等价映射
- resume 免费恢复；desktop 回放/实时天然同源

**压缩对抗全部消失**：快照不是 tool 结果，MicroCompact 无需保级特判；SessionMemoryCompact 保留一条低成本例外——Anchored Summary 生成时若有未完成项，把清单追加进摘要（保证压缩后模型不忘还有活没干）。

**改动面**：`Message` 是 record（值相等语义现含 `Id`，新增变体需核对）+ `MessageConverters` 双向映射 + JSONL 兼容（旧文件无此类型，按缺失回落"无清单"即可）+ run JSONL 透传路径核对。**类型设计注意**：MessageRecord 无类型枚举、仅 Role + ContentItem 多态——TodoSnapshot 的落盘形态需二选一：扩 `MessageRole`（如 `System` 角色带专用 ContentItem）或新增 ContentItem 多态变体；`ToolResultState.RetentionLevel` 先例证明"结构化状态字段随 jsonl 持久化、resume 继承"是既有模式，TodoSnapshot 顺同一模式走。desktop 直读 messages.jsonl 投影，落盘形态即桌面契约，变更需同步桌面侧。

**优点**：语义最正——存储里显式存在"当前清单"实体；消费端全是 `LastOrDefault()`；投影层零混居；MicroCompact 特判取消。
**代价**：估 +1 天（Message 类型 + 转换器 + 兼容测试），且触碰 Message 核心类型需谨慎评审。

### 3.3 路线 D：事件不落盘 + todos.json 状态文件（2026-11-10 追加）

**提出者：元培。** 核心主张：**事件只代表"事情发生了"（进程内广播，不落盘），`todos.json` 代表"最终状态"（唯一落盘物）**。

```text
写侧：TodoTool 执行 → 校验 → 进程内 yield TodoUpdatedEvent（实时消费）→ 写 todos.json（权威落盘）
读侧：实时 = 事件流；resume / 回放 = 读 todos.json
```

落盘位置：`~/.insighta/sessions/{id}/todos.json`。

**关键定性：这不是路线 C。** 路线 C 的问题是"独立 append log 重建了会话文件已有的机制"；路线 D 的 todos.json 是**状态文件**，与 Insighta 既有的一族落盘物同构：

| 数据 | 落盘物 | 形态 | 历史 |
|---|---|---|---|
| 会话记忆 | `memories/MEMORY.md` + `metadata.json` | 状态（整文件覆盖） | 无（仅当前） |
| 工具授权 | `permissions.json` | 状态（原子替换） | 无 |
| Artifact | `tool_results/*.txt` | 追加 | 有 |
| 对话 | `messages.jsonl` | 追加 | 有 |
| **todo（路线 D）** | `todos.json` | **状态（原子替换）** | **无** |

即：Insighta 早已确立"会话目录下的状态文件"这一模式，路线 D 只是把 todo 归入同一族，**不需要发明新机制**。

**实现要点：**

- 写入走 `SessionTodoStore`（接口化，便于测试与替换），格式：`{ "todos": [...], "updatedAt": "...", "messageId": "..." }`——`messageId` 用于对齐"这次变更对应哪条消息"，是回放一致性的锚点
- 原子写：临时文件 + `File.Move`（复用 `SessionToolPermissionStore` 的既有做法）
- 损坏/缺失回落：视作"无清单"（`undefined`），宁可显示占位符也不显示错误清单——与 `permissions.json`"宁可重问不放大授权"同一条安全直觉
- 时序纪律：**先让对应 tool message 落盘（`AddMessageAsync` 等待持久化），再写 todos.json**。最坏情况是状态落后一帧（面板短暂旧值），好于状态超前（面板显示模型还没说完的清单）
- 无锁：并发 `todo_write` 的结果天然是 last-writer-wins（原子替换 + 文件系统完成序），与整表替换协议语义一致，无需加锁
- `messageId` 来源：TodoTool 先写 tool message（获得生成的消息 id）再写 todos.json——锚点即"触发本次变更的那条 tool message"
- 写入侧宽松条目上限（如 100 条拒绝）：注入侧 `MaxItemsFullList` 截断防的是 token，防不了病态清单把 todos.json 与桌面渲染撑爆

**必须接受的产品语义代价：没有历史。**

- desktop **逐条回放**时拿不到中间态清单——回放到会话第 50 条消息时，面板只能显示最终清单（或按 `messageId` 判断"该快照是否已生效"，此前显示占位符）
- **审计追溯**（"这条待办是什么时候完成的"）无答案——只能从 `AgentToolStartEvent` 的实时流拿（若宿主当时收集了），或依赖 `~/.insighta/logs/` 文本日志

如果产品上明确"回放只看最终清单、不需要中间态"，这个代价是可接受的简化。

**代价还包含两条一致性负担：**

1. 两份文件（messages.jsonl + todos.json）无事务，靠时序纪律而非原子性
2. `messageId` 锚点语义要明确：它指向"触发这次 todo 变更的 tool message"。回放时据此判断快照生效位置，是缓解"中间态缺失"的唯一手段

**优点**：读路径极简（一行反序列化）；不碰 Message 核心类型；与 MEMORY.md / permissions.json 同族，架构一致；对 desktop 最友好；MicroCompact 特判取消（todo 不在 LLM 投影里）。
**代价**：无历史；一致性靠时序纪律；新增一套状态文件约定（原子写/损坏回落/并发）。

### 3.4 路线 D+：每轮 todo 摘要注入上下文（2026-11-10 追加）

**提出者：元培。** 在路线 D 基础上增加一条：**每轮把 `todos.json` 的摘要注入 System Prompt 的 Layer 4（Dynamic Context）**，从而免去 `get_todo` 类读取工具。

```text
写侧：不变（整表覆盖 → todos.json）
读侧：模型视角 = 每轮重建的 System Prompt 摘要（无需工具调用）
      宿主视角 = 实时事件 / todos.json
```

**为什么这个增强重要：** 路线 D 原本有一个不自然的短板——模型想看当前清单只能"再调一次 todo_write 重写整表"，即**用写操作实现读**，token 成本高且容易改坏内容。注入摘要后，模型获得免费的只读视图，清单永远是权威源的最新快照。

**与既有机制同构**：注入走的是 Insighta 已有的每轮动态上下文管线——`SystemPromptBuilder` 在 `AgentLoop` 每轮开头 `ReplaceMessage(0)` 重建 Layer 4，Skills / MCP / Memory 都在这条通道上。todo 摘要加入是**同一模式的复用，不引入新机制**。

#### 3.4.1 压缩对抗：问题彻底消失

注入通道是 **System Prompt，不是消息历史**：

- MicroCompact 只降级工具结果 → todo 摘要不受影响
- System Prompt 每轮整体重建 → 不存在"历史被压缩后清单丢失"
- 摘要内容来自 `todos.json`（权威源），不是从历史中抢救

因此路线 A 的两条压缩特判（MicroCompact 保级 + 摘要强制保留原文）在 D+ 下**全部不需要**，比路线 B 更干净——B 至少还需要"Anchored Summary 追加未完成项"这一条，D+ 连这条都不必需（因为 System Prompt 每轮都会带清单）。若仍希望在 LLM 摘要里留痕（供压缩后再 resume 的极端场景），可保留为可选项。

#### 3.4.2 注入格式

```markdown
## Current Todo List
- [completed] 探索项目结构
- [in_progress] 分析存储层
- [pending] 编写设计文档
(3 items — 1 completed, 1 in progress, 1 pending)
```

**截断策略**：超过 `MaxItemsFullList`（默认 20）条时，只列未完成项 + 全量统计：

```markdown
## Current Todo List
- [in_progress] 分析存储层
- [pending] 编写设计文档
(23 items — 20 completed, 1 in progress, 2 pending; completed items omitted)
```

**为什么默认全列**：模型需要知道"已经做过什么"以避免重复工作，这是只列未完成会丢掉的信息；而 `completed` 项在长清单里价值递减，故设数值上限。

**空清单处理**：整节不注入（零 token），与 Memory 无命中时不注入同一条规则。区分"从未写过"与"显式清空"对本通道无意义——两者都不注入。

#### 3.4.3 时序与提示词说明

- 摘要反映的是**本轮开始时**（即上一轮结束时）的清单状态。模型在本轮内调用 `todo_write` 后，上下文里的摘要不会立刻刷新
- 摘要节内加一行说明，避免模型困惑：
  > "Snapshot from the start of this turn; your latest `todo_write` call in this turn may not be reflected yet."
- 不做"同一轮内二次重建 System Prompt"的优化——模型刚写完知道自己写了什么，无需回读

#### 3.4.4 配置与装配

```csharp
public record TodoContextInjectionOptions
{
    public bool Enabled { get; init; } = true;
    public int MaxItemsFullList { get; init; } = 20;
    public bool IncludeCompleted { get; init; } = true;
}
```

- 挂在 `AgentConfig`（或 `SystemPromptParams` 的输入侧），默认开启
- 与 Skills / MCP / Memory 一起由 `SystemPromptBuilder` 组装，纯函数，便于单测
- 子代理：默认关闭注入（其清单对主会话不可见，注入无意义），随 todo 工具一起 Exclude

#### 3.4.5 与 prefix cache 的关系（v2.4 修正）

prompt cache 是字节级前缀匹配，System Prompt 是整个请求的第一块——**它内部任何变化都会打穿其后全部前缀，包括整个消息历史**，与变化点在 Layer 4 的头部还是尾部无关（v2.3"放 Layer 4 末尾保住前面更稳定内容"的论证在 cache 机制上不成立，已删除）。

真实的代价模型：

- **Turn 内零代价**：注入语义是"本轮开始时的快照"（§3.4.3），Turn 内 System Prompt 字节稳定，前缀缓存正常命中——即使本轮发生了 `todo_write`，下一轮注入也不变
- **Turn 边界一次**：凡上一个 Turn 发生过 `todo_write`，新 Turn 的注入内容变化 → 该 Turn 第一轮的全部历史缓存失效一次（uncached 重读）
- **与 Memory 注入同构**：`ActiveMemorySnapshot` 同样是"Turn 内冻结、Turn 边界可能变化"——Insighta 已在承担同量级代价，D+ 不是新增风险类别

判断：可接受。实弹观测项保留：`AgentContextUsageChangedEvent` + LLM usage 的 `cacheHitTokens` 对照启用/关闭注入两组；若命中率下降显著，`TodoContextInjectionOptions.Enabled` 一键退回裸 D（配 `get_todo` 补救）——有退路，不是单行道。

#### 3.4.6 结论：不需要 getTodo 工具

这是本增强最直接的收益——**工具面保持单工具 `todo_write`**：

- 读：每轮 System Prompt 摘要（免费、无工具调用、无轮次消耗）
- 写：`todo_write` 整表覆盖

对比 DSH：DSH 的模型 todo 视图只有工具结果的统计行 + 工具描述，**不注入当前清单**（假设"模型自己写的自己记得"）。D+ 更接近"todo 作为跨轮持久化计划"的语义，在长会话、多次 resume、压缩后继续的场景里有真实价值——模型不会因历史被压缩而忘记做到第几步。

**代价**：每轮多几百字节 System Prompt；prefix cache 命中率可能轻微下降（Layer 4 本就动态）；新增一个注入配置项与截断策略需要定义和测试。

**与各路线的关系**：D+ 的注入逻辑**独立于存储选择**——理论上 A/B 也可以加注入（那时读的是工具结果或快照消息）。但 D+ 与路线 D 的组合最自然：状态文件是天然的"当前快照"源，一行读取即可组装摘要，无需扫描消息历史。若最终选 B，注入同样可行，只是数据源换成 `LastOrDefault()` 的快照消息。

### 3.5 路线 C：事件 + 独立 append log——不推荐

`TodoUpdatedEvent` 保持进程内事件，由存储旁路写 `sessions/{id}/todos.json` **作为 append log**（每条事件追加一行）。

不推荐理由：把状态文件做成 append log，就要自己实现原子写、并发、损坏恢复、历史保留、压缩策略——全是 messages.jsonl 已免费提供的能力，重复实现是负收益。

**注意与路线 D 的区别**：同样是 `todos.json`，**状态覆盖（D）** 与 **事件追加（C）** 是两种完全不同的东西。D 归入既有状态文件族，C 是重新发明日志。路线 C 保留在此仅为完整性说明。

### 3.6 对比总表

| 维度 | A：工具结果即态（定稿） | B：TodoSnapshot 消息 | D：todos.json 状态文件 | **D+：D + 摘要注入** | C：append log |
|---|---|---|---|---|---|
| 存储改动 | 无 | Message 联合 +1 变体 + 转换器 | 新增状态文件 + Store | 同 D | 新文件 + 事件追加 |
| T1 估时 | 1.5 天 | ~2.5 天 | ~1.5-2 天 | **~2-2.5 天**（+注入管线与截断） | >2.5 天 |
| 权威源 | messages.jsonl（tool message） | messages.jsonl（快照消息） | todos.json | todos.json | todos.json（日志） |
| 模型读清单 | 历史中的工具结果（清单进投影，需保级） | 仅统计行 + 翻自己历史 arguments（间接） | 同左 | **每轮 System Prompt 摘要（免费）** | 同 B/D |
| 回放判据 | Metadata 过滤（每消费端从零实现） | `LastOrDefault()` | 一行反序列化 | 一行反序列化 | 扫末条 |
| 中间态历史 | 有 | 有 | **无** | **无** | 有 |
| LLM 投影 | 工具结果进历史（需保级） | 快照跳过 | 无关 | System Prompt Layer 4（不进消息历史） | 无关 |
| MicroCompact 特判 | 永久保留 | 取消 | 取消 | **取消（连摘要保留都可选）** | 取消 |
| resume 恢复 | 回放过滤可得 | 回放末条可得 | 读文件可得 | 读文件可得 | 扫末条 |
| 一致性保证 | 单文件，天然一致 | 单文件，天然一致 | 双文件，靠时序纪律 | 双文件 + 注入时序（见 §3.4.3） | 单文件 |
| prefix cache 影响 | 无 | 无（不进投影） | 无 | **轻微下降风险（Layer 4 再增动态区）** | 无 |
| 既有先例 | Metadata 管道已验证、消费缺位 | RetentionLevel 状态字段先例 | MEMORY.md / permissions.json 同族 | 同 D + **ActiveMemorySnapshot 动态注入同族** | 无 |
| 与 DSH 模型的关系 | 接受"两层合流"现状 | 向 "session ⊃ message" 靠近一步 | 同理念不同载体 | **同 D，并补上"模型视图"这一层** | 背离 |

### 3.7 建议

**主推路线 D+**：D 解决了"权威状态存哪"，D+ 解决了"模型怎么看"。这对组合把 todo 从"临时 scratchpad"升级为"跨轮持久化计划"：

- 模型视图零工具调用（每轮 System Prompt 摘要）
- 宿主视图零扫描（一行读 `todos.json`）
- 压缩对抗全部消失（不进消息历史）
- 与 Insighta 既有两条机制同构（状态文件族 + 动态上下文注入）

**分场景备选：**

- **若需要中间态历史** → **路线 B**：单文件天然一致、全历史、语义最正，代价 +1 天与一次 Message 类型评审。（B 同样可以叠加 D+ 的注入，只是数据源换成快照消息）
- **若只想最快验证产品价值** → **路线 A**：1.5 天最小路径，先看模型会不会用 todo、TodoPanel 有没有人看。
- **路线 C 排除。**

**共同收敛**：A/B/D/D+ 都不要求 AgentEvent 落盘。这条线上最重要的结论是——**"todo 是权威层的事实、不该污染 LLM 投影"这个 DSH 结论可以有多种载体**：DSH 用事件流容纳，Insighta 可以用状态文件容纳，模型侧则可以用动态上下文注入补上 DSH 靠"事件 → 工具结果"顺带得到的视图。约束在语义不在形式。

**已拍板（2026-11-11）：**

1. desktop 回放不需要中间态清单 → **路线 D+ 定案**（TodoPanel 是当前态面板；审计靠 logs + messageId 锚点）
2. prefix cache 的 Turn 边界代价与 Memory 注入同量级，可接受（§3.4.5；实弹观测保留退路）
3. `Index` 加（写入时生成，模型不输出）
4. `get_todo` 不做（§3.4.6；实弹若出现查询需求再补）

## 4. 路线无关的共同设计

无论 A/B/D/D+，以下设计一致：

**数据模型**：`content + status(pending|in_progress|completed)` 三态，整表替换协议；不做 id / priority / activeForm / 依赖。可加自动编号 `Index`（写入时生成，模型不输出）供桌面渲染 diff——小改进，可选。

**不做增量协议**（add/complete/toggle）：整表重写 token 成本低，增量引入 id 稳定性问题，正是 DSH 刻意避开的。

**校验**：schema 层严格拒绝未知字段（DSH 的 `additionalProperties: false` 等价物）；执行层 trim 非空、内容去重。

**不做 `allowParallelInProgress` 配置面**：Insighta 子代理默认并行、主代理交互串行是宿主事实，提示词按 `ParallelToolExecution` 动态措辞即可，不必做独立配置。

**工具面**：单一工具 `todo_write(todos)`；输出 `{todos, counts}`，render 一行统计；非 Agent 调用者拒绝。**D+ 下不提供 `get_todo` 读取工具**——模型视图由每轮 System Prompt 摘要承担（§3.4.6）。

**子代理**：`AgentConfig` 可 Exclude；子代理 Profile 默认排除（子会话清单对父会话不可见）。

**清单生命周期——与 DSH 刻意不同**：DSH 的 `turn/start` 清空是 standing-plan 语义（每轮工作计划）；Insighta 用户一轮说三件事、隔天回来说"继续"是常态，采用**会话级清单**：跨 Turn 保留，显式写空（`todos: []`）才清。全部 completed 时 TodoPanel 显示打勾收尾态；新任务首个 todo_write 自然整表替换旧清单，无需清除逻辑。这是产品语义选择，技术上随时可切换。

**消费端纪律**：只信整表替换，不 merge、不按 content 判重——发现需要 merge 说明协议漏了，在生产端补。**区分"从未写过"（占位符）与"显式空"（空面板）**，与 DSH 投影 `null` 的意图相同。

**时序与落盘顺序纪律（路线 D/D+ 专属，其余路线单文件天然满足）**：TodoTool 内部严格执行一条顺序链——`校验 → 写 tool message（获得 messageId）→ 等待落盘 → 写 todos.json → 返回工具结果`；toolEnd 事件由 executor 在结果返回后才发出，因此消费端看到工具结果时，messages.jsonl 与 todos.json 都已写完，不存在"面板已更新、聊天流还是旧的"倒挂窗口。双文件无事务，唯一的不一致窗口是消费端在 toolEnd 之前主动 `getTodos`：读到旧状态（落后一帧）。取舍原则：**状态落后可接受，状态超前不可接受**——面板不得显示模型还没说完的清单。

**CLI 不加面板**：终端渲染成本高，模型自见清单即够（定稿原案维持）。

## 5. 实施清单

**T1 核心——路线 D+ 版（估 ~2-2.5 天，主推）：**

- [ ] `Agent/Models/TodoUpdatedEvent.cs`：进程内事件（**不落盘**），含 `Todos` + `MessageId`；`AgentEvents.cs` 注册 wire tag `todoUpdated`（run 协议透传用）
- [ ] `Tools/BuiltIn/TodoTool.cs`：`todos` 数组参数，整表校验（trim/去重/未知字段拒绝）→ yield 事件 → 等待 tool message 落盘 → 写 `todos.json` → 返回 `{todos, counts}`
- [ ] 工具 description 三约束（§6.2 第 4/5/6 条）：恰好一个 in_progress（措辞按 `ParallelToolExecution` 动态生成，§4）；调用后不在正文复述清单；仅用于 ≥3 步的多步任务
- [ ] `Agent/Storage/ITodoStore.cs` + `SessionTodoStore`：`~/.insighta/sessions/{id}/todos.json`，原子写（临时文件 + `File.Move`），损坏/缺失回落"无清单"，参考 `SessionToolPermissionStore`
- [ ] `AgentFactory`：有 sessionId 时注册 store；resume 时读取作为初始清单
- [ ] **注入管线**：`TodoContextInjectionOptions`（Enabled / MaxItemsFullList=20 / IncludeCompleted）+ `SystemPromptBuilder` 组装 `## Current Todo List` 节（纯函数，空清单不注入，超限截断为"未完成 + 统计"），放在 Layer 4 末尾
- [ ] 提示词加一行时序说明（"Snapshot from the start of this turn..."）
- [ ] 子代理默认关闭注入（随 todo 工具 Exclude）
- [ ] 单测：协议校验、事件顺序（message 落盘先于状态文件）、原子写、损坏回落、注入格式（全列表/截断/空清单）、System Prompt 快照锁定
- [ ] 观测：`cacheHitTokens` 启用/关闭注入对照（§3.4.5）

**T1 核心——路线 D 版（估 ~1.5-2 天，无注入）：**

- [ ] 同上，去掉注入管线三项
- [ ] `SessionMemoryCompactStrategy`：Anchored Summary 追加未完成清单（裸 D 必需——无注入时压缩后模型彻底看不到清单）

**T1 核心——路线 B 版（估 ~2.5 天）：**

- [ ] `Message` 联合新增 `TodoSnapshotMessage`；`MessageConverters` 双向映射；JSONL 旧文件兼容测试
- [ ] `Tools/BuiltIn/TodoTool.cs`：`todos` 数组参数，整表校验（trim/去重/未知字段拒绝）→ `AddMessageAsync` 写快照 → 返回 `{todos, counts}`
- [ ] `ToLlmMessage` 投影跳过 TodoSnapshot（单测锁定）
- [ ] 注入管线（可选，数据源换成 `LastOrDefault()` 快照消息）
- [ ] `SessionMemoryCompactStrategy`：Anchored Summary 追加未完成清单
- [ ] 单测：协议校验、快照落盘同序、last-write-wins 回放、投影跳过、压缩摘要含清单

**T1 核心——路线 A 版（估 1.5 天）：**

- [ ] `Tools/BuiltIn/TodoTool.cs`：同上校验，`ToolResult.Metadata` 带 `kind: "todo"` + 序列化清单
- [ ] MicroCompact：todo 结果保持 Preview 级
- [ ] `SessionMemoryCompactStrategy`：Anchored Summary 追加未完成清单
- [ ] 单测：协议校验、Metadata 识别、压缩行为

**T2 消费端（估 1 天，依赖 T1）：**

- [ ] desktop `aware-backend.ts` getTodos：按路线取数（D/D+：读 `todos.json`；B：回放扫 TodoSnapshot 末条；A：按 Metadata 过滤工具结果）——删 stub
- [ ] 实时更新：实时事件/工具结果 → `session.todos = todos` 整表赋值
- [ ] TodoPanel / LAN 卡片点亮；"从未写过"与"显式空"区分呈现
- [ ] CLI：EventRenderer 的 ToolEnd 预览显示统计行即可

**验收：**

- 集成：写入 → 持久化 → resume → 清单一致（`AgentArtifactRoundTripTests` 同款模式）
- 实弹：`insighta run` 会话验证落盘与恢复；desktop typecheck + 目标测试
- 实机装配验证：`insighta chat` 实调一次 todo_write（Vision 装配缺口教训：注册链与容器链两条线，单测测不出）
- **D+ 专项**：多轮会话中清单变化后 System Prompt 实际内容核对（日志/调试输出）、prefix cache 命中率对照

## 6. 外部方案对照（2026-11-10 五方调研 + Agno 补充）

> 调研材料来自四路子代理，均直接 fetch 官方源码/文档（web_search 后端 402 不可用，无搜索摘要介入）。目的：用业界实践反观 A/B/D/D+ 决策。

### 6.1 五方速览

| | 工具形态 | 数据模型 | 协议 | 存储 | 模型视图 | 压缩处理 |
|---|---|---|---|---|---|---|
| **DSH** | `todo_write` 单工具 | content+status 三态，极简 | 整表替换 | 会话事件流 `todo/write`（专用事件，一等公民） | 不注入清单（工具结果统计行自见） | 无需处理（不在投影输入） |
| **Claude Code** | TodoWrite→已演进为 Task 系列（TaskCreate/Update/List，带 id/依赖） | content+status+**activeForm**（进行时短语，纯 UI 用）→ 后来加 `deleted` 态 | 整表替换 | `~/.claude/tasks/`（现役）+ transcript JSONL；`todos/` 已 legacy | 不注入；旧版 TodoRead 补丁已废弃（改 tool_result 回显） | **官方明言 "Tasks persist across compactions"**（保留清单快照/摘要带清单）；按模型裁剪工具（新模型默认不给，理由：上下文成本） |
| **Codex CLI** | `update_plan` 单工具（+可选 explanation） | step+status 三态 | 整表替换，schema 强约束"至多一个 in_progress" | 无独立存储——随 rollout JSONL，resume 重放 | **刻意低可见**：不注入、不重注入，靠历史留存 | **零特殊处理**（跟随普通消息压缩） |
| **Gemini CLI** | `write_todos` 单工具 + **plan mode 正交**（enter/exit_plan_mode → markdown 文件） | description+status **五态**（+cancelled/blocked） | 整表替换，硬校验单 in_progress | 无独立存储——`ToolResult.returnDisplay` 随会话 JSONL；"Todo state is scoped to session" | 不注入；UI 反向扫描 history 取最近含 todos 的结果 | 随普通压缩；另有 tracker_*（DAG 依赖）实验升级线 |
| **pi** | **无内置，作者明确拒绝**（"todo 清单 confuse 模型多于帮助"）；仅 examples 扩展 | 两态布尔（done），无三态 | **增量 action**（add/toggle/clear） | 存 tool result `details`，resume=重放分支（**分支安全**：fork 后 todo 自动回到那一刻） | 不注入；`/todos` TUI | 无此问题（状态在消息流里） |
| **Amp** | `todo_read`/`todo_write` **分离双工具** | 与 Claude Code 同源 | 整表替换 | 未公开详述 | 未公开详述 | 未公开详述 |
| **Cursor** | **无 todo 工具**；Plan Mode（一等公民）+ Checkpoints | 计划=可编辑 markdown | — | 计划文件 + 轮次快照 | — | "go back to the plan instead of fixing an in-progress agent" |

来源：DSH packages/todo（GitHub blob 直读）；Claude Code code.claude.com docs（tools-reference / interactive-mode / agent-sdk/todo-tracking / claude-directory）；Codex codex-rs/protocol/src/plan_tool.rs + handlers/plan.rs + gpt_5_2_prompt.md（GitHub 直读）；Gemini CLI gemini-cli packages/core/src/tools/{write-todos.ts,tools.ts} + docs/tools/{todos.md,planning.md}（GitHub 直读）；pi piagent.fyi docs + mariozechner.at 博文 + earendil-works/pi examples/extensions/todo.ts（GitHub 直读）；Amp ampcode.com/docs/cli/streaming-json（tools 数组实证）；Cursor cursor.com/docs。

### 6.2 对我们决策的印证

**强印证（三家独立收敛）：**
1. **整表替换 + 三态**是主流收敛（DSH/Claude Code/Codex/Gemini 四家同款）；pi 用增量是因为它只有两态布尔，不足为凭。
2. **不建独立存储、随消息流持久**（Codex/Gemini/pi 三家实证）——路线 A 的外部佐证；pi 还验证了**分支安全**（按 parentId 重放，fork 后 todo 自动回到那一刻），Insighta 未来若做 branch/fork 天然受益。
3. **无 todo 专用事件**（pi/Amp/Codex 三家复用 tool event）——我们不走"新事件类型"是对的。

**需要吸收的补充约束：**
4. **"exactly one in_progress" 应写死在工具 description**（Codex/Gemini 都强制；Codex 还禁止 pending→completed 跳跃、禁止事后批量补完成）。我们的 D+ 校验层已有"超限拒绝"，但**提示词侧要同步写明**——参考 Codex gpt_5_2_prompt.md 的行为规范粒度。
5. **调用后不复述清单**（Codex 明令）——D+ 注入摘要后更要加这条：模型看到注入清单后容易在正文里复读整表（浪费 token + 双份渲染）。写进工具 description 或 core-instructions。
6. **限定使用场景**（Gemini description 自带反例："测试跑不通这种紧循环不要用"；pi 认为清单 confuse 模型）——description 加一条"仅用于 ≥3 步的多步任务"。
7. **主动性引导（When to Use）**（2026-11-11 桌面验收实证补充）：Claude Code 的 description 以 When to Use 开篇，我们的初版只有约束没有邀请——空清单冷启动时 Layer 4E 不注入（§3.4.2），工具列表是唯一信号，"仅用于 ≥3 步"读起来像限制，agent 直到用户提醒才建清单（T2 验收会话连续多轮靠用户提醒）。修复 = description 加 When to Use 段（任务先建清单 / in_progress 与 completed 即时写 / 新工作先入清单）+ core-instructions.txt 加 "Task List Management" 章节（Layer 1 契约；`todo_write` 可用性条件化措辞，子代理经 Exclude 排除工具后由既有 Runtime constraints 消解冲突）。

**反观 D+ 的定位：**
7. 五家中**没有任何一家每轮注入清单到 system prompt**——Claude Code 靠 tool_result 回显，Codex 靠历史留存（刻意低可见），Gemini/pi 靠消息流。D+ 的"每轮注入"在业界是超前的，它的代价（prefix cache）也是独有的。但这正是 D+ 的价值所在：**Claude Code 官方承认 "persist across compactions" 需要特殊处理**（我们的压缩特判），Codex 则干脆不管（压缩后计划可能丢失）——D+ 用注入通道一劳永逸地解决了这两家各自用补丁或忽略的问题。D+ 是"已知 tradeoff 的主动选择"，不是偏离主流。
8. **Claude Code 的演进方向是警示**：TodoWrite（三态无 id）→ Task 系列（带 id/依赖/详情，默认开启、按模型裁剪），说明"整表替换三态"是**够用但受限的历史形态**，长任务/跨轮引用单项的需求会推动演进。Insighta 坚持极简是对的起步选择，但应在 TODO.md #35 记录这个演进方向，避免未来重复讨论。
9. **activeForm 的教训**：Claude Code 为 UI 加了进行时字段，结果模型每次产出两份同义文案（token 翻倍、易不一致，SDK 甚至要修模型写错的键）。我们不加此字段的决策被反向印证——UI 需要的进行时展示可由消费端从 content 推导或让前端截断。
10. **正交拆分可借鉴**（Gemini/Cursor）：todo 清单（执行进度）与 plan（跨会话计划文件）分开。Insighta 的 `planner` 子代理模板已覆盖 plan 侧，本次只做 todo 侧，不合并。

### 6.3 对压缩问题的最终回答

五方对照后，"压缩怎么处理"有三种业界答案，对应我们的选择：

| 业界答案 | 代表 | 对应我们 |
|---|---|---|
| 特判保留 | Claude Code（"persist across compactions"） | 定稿路线 A 的两条特判 |
| 不管（跟随普通压缩） | Codex、Gemini、pi | 若压缩后模型丢失计划，接受 |
| **通道隔离（根本不进压缩管辖区）** | DSH（投影 fold 排除） | **D+（System Prompt 注入，每轮重建）** |

D+ 是把 Claude Code 的"必须特殊处理"变成"结构性不需要"——这让它成为五方实践之上的一致性最优解。

### 6.4 补充调研：Agno（第六方，2026-11-11）

Agno（agno-agi/agno，原 phidata，Python）走 **SDK + AgentOS 控制面**的全栈平台路线：声明式 Agent（model + tools + knowledge + db + memory + session_state 一体组装）+ 托管运行时（REST/MCP/认证/durable execution/Tracing）。与 Insighta 的"本地优先"是不同产品路线，无对错。

**与本文最相关的设计——`session_state` 插值 = D+ 的 Python 版先例：**

- 应用状态是普通 dict，工具经 `RunContext.session_state` 读写、run 结束落库、**`{key}` 直接插值进 instructions**（如 `{shopping_list}`）、`add_session_state_to_context` 注入 system message
- 结构与 D+ 一一对应：状态存 DB/文件（权威层）✓ 工具经上下文对象读写 ✓（`ITodoStore`）声明式注入提示词 ✓（Layer 4）原子落库 ✓（时序纪律）
- **结论：D+ 不是激进设计，有被生产验证过的血统**。Agno 的教训也直接可用：其 MemoryTools 不校验 user 归属（官方自标越权风险）——`SessionTodoStore` 必须绑定 sessionId 隔离

**其他可借鉴点：**
- **存储与注入彻底解耦**：db 持久化一切但默认不注入，`add_history_to_context` + `num_history_runs` 显式控制——Insighta 的 `ToLlmMessage` 投影规则目前是隐式的，参数化思路值得上下文管线演进时参考
- **事件完备度**：RunEvent 覆盖 ModelRequestStarted/Completed（带 token metrics）、Compression 事件——Insighta 砍掉的 auto-retry 事件、TODO"区分流式 usage 与真实 0"，Agno 在事件层给了位置
- **Workflow vs Team 分界清晰**（固定控制流 vs 动态委派）——与 §7.4 的判断一致：编排溯源才需要事件流，动态协作 delegate 就够

**反面教材：**
- **性能宣传争议**："10,000x faster than LangChain"被 HN 用 pyinstrument 拆穿（量的只是 SSL 初始化时点差异），README 后来撤下性能宣传。教训：框架 benchmark 要量真实负载热路径，不量初始化
- **Team 模式协调成本**：leader 是独立 LLM 节点（拆解→委派→综合），成员共享 session_state 且并行更新**非原子**（浅拷贝/深拷贝再 merge）——官方自己建议"省 token 用单 Agent"。**为 Insighta 的 delegate 优先决策背书**：常驻多角色会话的 token/延迟成本结构性高于单次任务委托
- **API 表面多套写法**（legacy flags + phidata 迁移残留）导致"找不到 API"批评——印证 `DelegationToolNames` 式单一事实来源的价值
- **无 todo 机制**（think/analyze 只是草稿纸，无状态无持久化）——第六家印证"todo 不是框架标配"，Insighta 是主动补差异化能力

## 7. 后续特性的架构适配：Subagent 与 Goal（2026-11-11）

> 拍板 D+ 后的追问：现架构（message 权威层 + 状态文件族 + 事件只做广播 + Layer 4 注入）能否撑住下一阶段的 subagent 与 goal。结论：都合适，且是同一模式的第二、第三个应用；现架构的真正考验在 L3 编排。

### 7.1 Subagent：现架构的受益者

Subagent 体系（delegate / delegate_batch / pi 混合编组）已落地，验证点：

1. **会话隔离天然成立**：每个子代理是独立 session（自己的 messages.jsonl / memories / tool_results），权威层按会话分治，父子间只传工具结果（脱敏 + artifact 外置）——不需要事件层参与
2. **能力收紧是纯工具面机制**（`ToolRegistry.Exclude` + 静态预授权），与存储无关
3. **#34 S1 需要先补两个出口，不是"顺水推舟"**（v2.6 修正）：委派结果的 `ToolResult.Metadata` 进程内透传已实证（`ToolResultProcessor` 原样保留），但 SubagentRunCard 的消费端在进程外——实时侧 `AgentToolEndEvent` 无 Metadata 字段（wire `agentToolEnd` 带不出 agent/model/tokens/childSessionId），回放侧 `MessageRecord`/`ToolResultState` 不落盘 Metadata（回放唯一路径 messages.jsonl 上没有 subagent 数据）。S1 的真实工作量就是补这两个出口（CLI 侧约 1 天；delegate_batch 一次 tool call = N 个子运行，载荷须为数组形态 `subagentRuns[]`）；管道段已通，出口段是增量
4. **实时进展靠广播通道**：`IToolProgressReporter` → `AgentToolProgressEvent` 转发，实时不需要持久化——恰好验证"实时走事件、权威走文件"的分工

### 7.2 Goal：状态文件族的新成员，不是新机制

DSH 的 goal（create/update/get + 自动 continuation 轮次）本质是跨轮存活的目标态。映射到现架构：

| DSH 概念 | Insighta 对应 |
|---|---|
| goal 持久化（跨 continuation 存活） | `sessions/{id}/goals.json`——**状态文件族第三个成员**（permissions.json / todos.json 同构：原子写、损坏回落） |
| 自动 continuation 轮次 | AgentLoop 层的循环策略（类似 `MaxNoProgressRounds` 的姊妹常量） |
| 模型视图 | **复用 D+ 注入通道**——goal 状态进 Layer 4，与 todo 摘要同节（"当前目标 + 当前进度"） |
| 实时推送 | 进程内事件（goalUpdated），run 协议透传 |

即 goal 是 todo 模式的复制：状态文件（权威）+ 进程内事件（实时）+ Layer 4 注入（模型视图）。todo 趟出的路全部复用——含"先落盘消息再写状态文件"的时序纪律与损坏回落安全直觉。

### 7.3 架构债预警：状态文件基座抽象

三个特性连续评估后浮现的模式：

```text
sessions/{id}/
  messages.jsonl        ← 对话（权威）
  permissions.json      ← 工具授权状态
  todos.json            ← 任务清单状态（即将，D+）
  goals.json            ← 目标状态（未来）
  memories/MEMORY.md    ← 会话记忆状态
  tool_results/*.txt    ← artifact
```

每个状态文件各自实现原子写、损坏回落、加载/保存、resume 读取——`SessionToolPermissionStore` 已写一遍，`SessionTodoStore` 第二遍，goal 是第三遍。**提前可见的重复**。

**建议**：todo 落地时把 `ITodoStore` 的通用部分抽象为"会话状态文件基座"（统一原子写/回落/路径规则），goal 直接继承。几十行代码的抽象，避免第三遍复制时再补。

### 7.4 现架构的 expiry date：L3 Orchestrator

唯一让"message 权威层 + 事件不落盘"真正吃紧的是 L3 编排：多 Agent 协作需要**跨会话的执行溯源**（哪个 agent 何时做了什么、DAG 各节点状态）——天然是事件溯源需求。到那一步，"事件即权威层"的架构演进（本文 v1 曾误当 todo 方案提出的形态）不再是过度设计，而是必须项。

**路线图判断：**

1. **Subagent 可观察（#34 S1）**：先补 Metadata 双出口（`AgentToolEndEvent` 事件字段 + `MessageRecord` 落盘字段），desktop 侧随后消费——管道段无阻力，出口段是真实工作量（§7.1.3）
2. **Goal**：状态文件族 + D+ 注入模式复制，先抽通用状态文件基座
3. **L3 Orchestrator**："事件即权威层"演进的真正触发点；届时 todo/goal 从各自状态文件迁到事件流是顺手的——D+ 的消费端契约（整表赋值、last-write-wins）在两种形态下完全相同，迁移只动生产端

### 7.5 "用 tool event 承载 todo"的形态分析（存档）

拍板前曾讨论"直接用事件承载 todo"（DSH 式）。事件本身很简单（`TodoUpdatedEvent(Todos, MessageId)` 注册 wire tag、yield 一行、消费端一行赋值），但"承载"意味着回答 resume，于是分叉为两种形态：

- **形态一：事件 + 独立落盘**——即已拍板的 D+，事件只管实时广播
- **形态二：事件本身落盘**——把权威层升级为事件流：messages.jsonl 混入事件行（污染 Message 单义性）或另建 events.jsonl（绕回路线 C）；回放从单条映射变为 fold；Message 值语义/计数/token 估算全面联动。实质是 **message-authoritative → event-authoritative 的范式迁移**（估 1-2 周），为 todo 一个功能付出此代价收益倒挂

结论：短期 D+；形态二记为独立架构演进项（触发点 = L3 编排），届时迁移成本可控（消费端契约不变）。

## 8. 结论

DSH 与 #35 定稿在两个根本点上一致：**整表替换 + last-write-wins**、**todo 态不建事件日志存储**。

真正的分歧只有一个：**todo 这个"权威层事实"在 Insighta 现有存储里放在哪，以及模型怎么看到它**。DSH 靠 "session ⊃ message" 的事件流天然容纳；Insighta 的权威层与 LLM 投影合流于 messages.jsonl，于是有四个诚实的选择：

- **A** 塞进工具结果（快，但长期税：每消费端实现识别 + 压缩特判永久）
- **B** 给权威层开一个非对话消息的口子（+1 天，语义闭合，全历史）
- **D** 另立 `todos.json` 状态文件（最轻，与 MEMORY.md/permissions.json 同族，但无历史）
- **D+** 在 D 基础上每轮把摘要注入 System Prompt Layer 4（**主推**：模型零工具调用读清单，压缩对抗彻底消失）

一句话：

> **todo 属于 session 层的事实、message 层的例外。DSH 用事件流容纳它；Insighta 用状态文件承载它（D/D+），并用动态上下文注入补上 DSH 从"事件 → 工具结果"顺带得到的模型视图——载体不同，语义一致。**

已拍板（2026-11-11）：**路线 D+**；cache 同 Memory 量级可接受；Index 加；getTodo 不做。后续：更新 [TODO.md #35](../TODO.md) 定稿（实施依据改为本文 §5 T1 路线 D+ 版，并按 §6.2 第 4/5/6 条补工具描述约束），归档本文；todo 落地时同步抽"会话状态文件基座"（§7.3），为 goal 与后续状态文件铺路；"事件即权威层"记独立架构演进项，触发点 L3 Orchestrator（§7.4）。\n> v2.10（2026-11-11）**回显双通道与委派并发闸门**（外部 review 驱动）：
> - **模型视图双通道定稿**：System Prompt 注入快照 Turn 内冻结（prefix cache），此前与工具描述「上下文里已有最新清单」的措辞矛盾——多步任务中 mark 完状态后模型看不到注入视图更新。修复选 tool result 回显（Claude Code 同款）：TodoTool 成功结果改为「统计行 + FormatList 清单全文」，描述与 core-instructions 同步改为「tool result echoes the updated list」。注入冻结语义不变（D+ 拍板维持）。
> - **BatchDelegateTool 并发闸门**：Task.WhenAll 直发 10 路无资源压制（pi 外部子代理 = 10 个 Node 进程）。加 SemaphoreSlim（默认 4，构造可调，1-10 校验），InvokeGatedAsync 包装、取消感知；失败隔离语义不变。默认 4 依据实弹记录（上游滚动窗口 4 并发曾挂 3）。
> - 测试：TodoToolTests 回显断言 +1、BatchDelegateToolTests 闸门峰值/构造校验 +2（GateRecordingAdapter 不等兄弟到齐，避免闸门下死锁）；Agent 469 / Cli 150 / Subagents 77 全绿。
