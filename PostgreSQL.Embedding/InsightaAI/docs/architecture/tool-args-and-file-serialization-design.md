# write_file 大参数丢失与同文件编辑竞态：根因实证与修复设计

> 状态：v2 方案定稿（2026-12-21），修复已实施并通过验证。基线：worktree `D:\Projects\worktrees\fix-tool-args-edit-race`，分支 `fix/tool-args-edit-race`，基于 `research/desktop-ui` @ 98584bc9。
> 来源：会话落盘扫描 + 2026-12-21 实弹探针（根因直证）+ 主流框架调研（MEAI/pi/LangChain/Vercel）+ pi-coder 两轮 review（R1-R10）+ v2 review（Q1-Q7 全 confirm）。

## 1. 问题 A：write_file 大内容时参数整体丢失

### 1.1 实证数据（落盘扫描 + 实弹）

- 扫 2026-10 起全部 `messages.jsonl`：`write_file` 空 arguments（`{}`）**37 次**、`edit_file` 1 次；无"部分字段缺失"或"非法 JSON 字符串"——参数要么完整、要么整体消失。
- 大小相关性：空参数全部出现在写大文件；小参数调用几乎零失败。模型：全部现场为 **glm-5.3-flash**。
- 挣扎模式：12-16 现场 40 秒间隔 5 连败；12-18 现场 turn `rounds=11, outputTokens=15587, status=Failed`，26 秒后改分段写（4727 字符）即成功。
- **2026-12-21 实弹探针**（135KB 单次 write_file 复现任务，诊断日志直捕）：

```
pump done: reason=ToolCalls  lastEvent=toolcall_delta  outputTokens=64
pump done: reason=ToolCalls  lastEvent=toolcall_delta  outputTokens=3512
pump done: reason=ToolCalls  lastEvent=toolcall_delta  outputTokens=1640
pump done: reason=MaxTokens  lastEvent=toolcall_delta  outputTokens=4096   ← 与落盘 write_file arguments={} 精确对齐
```

### 1.2 根因链（实弹钉死）

1. glm-5.3-flash 单响应输出预算 4096 tokens；模型 write_file 135KB（需 ~34K tokens）在参数 delta 中途被 `finish_reason=max_tokens` 掐断。
2. **主现场 adapter 是 Anthropic 兼容端点**（诊断直证 `provider=anthropic`，非 OpenAI chat completions）。三家流式路径（Anthropic/Gemini/OpenAI-chat）的 adapter 都只发 `ToolCallStartEvent` + N×`ToolCallDeltaEvent`、不发 End（`AnthropicAdapter.cs:378-383` 只发 Delta）→ 参数流唯一汇点 `LlmStream.cs:233-240 FinalizePendingToolCalls`，`Deserialize` 抛异常后 catch **静默替换为 `{}`**。
3. `ToolRegistry.ParseArguments` 把 `{}` 变空字典 → `ToolArgumentReader` 抛 `Missing required parameter` → 工具报错 → 模型重试 → 循环挣扎。
4. 残缺 JSON 必然产出的原因：finalize 解析无 repair 逻辑，JSON 对象前缀可解析当且仅当完整闭合——截断必产出非法 JSON（pi v2 review 修正：不存在"合法但残缺"形态，那需要 salvage parser）。

**实验副产物教训（yield 语义陷阱）**：诊断埋点放在 `yield return parsedEvent;` 之后**永远不执行**——`LlmStreamImpl`（`LlmStream.cs:73-78`）收到 DoneEvent 即 `yield break` 并 dispose 泵迭代器。正式实现中泵内任何完成信号处理必须放在 yield 之前。

### 1.3 同族静默点全清单（v2 review 修正，共六处）

1. `LlmStream.cs:238` — finalize catch（**三家流式公共汇点，主现场**）
2. `OpenAIAdapter.cs:435` — 非流式 ParseToolCall catch
3. `OpenAIResponseAdapter.cs:467` — Responses done 事件 catch
4. `OpenAIResponseAdapter.cs:575` — Responses 非流式 catch
5. `AnthropicAdapter.cs:71-76` — ParseStreamEvent 外层 `catch { return null; }`（delta 结构畸形即丢事件，v1 清单遗漏）
6. `AnthropicAdapter.ParseToolUseBlock` 非 stream 缺 input 兜底 `{}`；`GeminiAdapter.ParseFunctionCallBlock` 同形（低频顺带）

另有独立丢参路径：`OpenAIAdapter.cs:397-406` 首 chunk 带 name 时丢弃同 chunk arguments（网关不做增量流式时全丢）→ 已用复合事件修复。

### 1.4 业界对照（2026-12-21 调研）

| 框架 | 处理方式 | 启示 |
|------|---------|------|
| MEAI（dotnet/extensions） | 解析失败包装 `InvalidOperationException` 存 `FunctionCallContent.Exception`，FunctionInvokingChatClient 不执行并把异常信息回喂模型 + 连续失败上限 | 与"拒绝执行 + 错误回喂"同构，权威背书 |
| pi（earendil-works/pi agent-loop.ts:484） | 消息级拦截：stopReason=truncated → 该消息全部 tool calls 失败，文案 "was not executed: the response hit the output token limit... Re-issue"，terminate:false | 消息级拦截直接来源 |
| LangChain | 解析失败分流 `invalid_tool_calls`（保留 args 原文 + parsing_error），不自动执行 | 分流思想同构 |
| Vercel AI SDK | `StreamingToolCallArgumentState` 结构扫描服务流式 UI | 关注点不同，参考价值低 |
### 1.5 方案演进：v1（MalformedArgumentsJson 字段）→ v2（无字段，消息级拦截为主）

v1 为 `ToolCallBlock` 加 `MalformedArgumentsJson` 标记字段 + ToolRegistry 检测拒绝。pi v2 review（Q1-Q7 全 confirm）裁决**废弃**，理由：

- 字段能抓的场景与消息级信号（FinishReason=MaxTokens）完全重合——实弹 4/4 轮全部如此；
- 字段理论上的独特价值（"残缺但合法 JSON"）在本实现不成立（见 1.2 第 4 条，无 repair 逻辑）；
- 拦截动作天然存在：`{}` 缺参时 ToolArgumentReader 本来就报错不执行，字段只改善文案；
- v1 的两个硬 blocker（String 形态回传 400 毒化、ToolRedactionContextFactory 崩溃）与 MessageConverters/desktop 兼容矩阵、往返测试在 v2 下**全部不存在**。

业界调研背书"拒绝 + 回喂"方向（MEAI FunctionCallContent.Exception / pi 消息级拦截 / LangChain invalid_tool_calls 分流）。

## 2. 问题 B：同一文件工具调用串行

### 实证数据

- AGENTS.md 记录真实事故：并行 edit 同文件，第二个基于旧快照覆盖第一个，静默丢改动。
- 10 月以来工具错误：`not_read_yet` 71 次、`modified_since_read` 10 次。
- 代码事实：`FileEditTool` 四步（取缓存 → freshness → write → RecordRead）非原子；`AgentLoop.cs:340` + `ToolCallExecutor.cs:87` `Task.WhenAll` 真并发；`FileWriteTool` 不参与 FileReadState；`FileReadTool` 每次 RecordRead 且有 1 秒 mtime 容差。

### 方案（两层，用户提出同文件分桶，pi review 补充兜底）

**层 1 — 执行器同文件分桶串行**：
- `ExecuteToolsParallelCoreAsync` 同批 toolCalls 按规范化 `file_path` 分桶（edit/write/read 三类）；不同桶/非文件工具保持 `Task.WhenAll` 并发。
- 同桶内按原始顺序串行，沿用 sequential 路径的 per-tool channel 语义（前一个 ToolEnd 消费完再启动下一个）。
- 解析不出 file_path 的调用（如问题 A 的 `{}`）不强行归桶，由层 2 兜底。

**层 2 — FileMutationGate 兜底**：
- per-agent `ConcurrentDictionary<string, SemaphoreSlim>`，key 走 `FileReadState.NormalizeKey()` 单一事实源（GetFullPath + OrdinalIgnoreCase）。
- edit/write/read 三工具进锁域；锁内重取 mtime + readInfo + 重跑 freshness（pi R6 洞 1：锁外缓存复用会让锁白加）；write 后 RecordRead（append 读回全文）。**异常路径不做 ClearRead**（实施 review 修正：简报所称"锁内 Clear"失实——原 FileEditTool 在 write 失败后调 `RecordRead(filePath, null, ...)` 清缓存，会放大既有 71 次 `not_read_yet`；本轮不扩大改动面，intentional 保留原行为，记此备查）。mtime 采样方向：append 分支采样在 Append 之后、readback 之前（fail-safe：外部写若落在 readback 期间，content 含新内容但 mtime 旧 → freshness 触发重读；反之会基于旧快照静默编辑）。覆盖写分支采样在写之后——采样在写之前会让写操作本身更新 mtime，导致 write→edit 直通每次被迫 re-read（实施 review 实测回归，已回退）。
- 职责收敛为兜底：跨轮 write→edit 缓存过期、bash 隐式写之外的文件竞态；同批同文件的竞态由层 1 从计划层消除。

### pi review 其他修订

- 锁 acquire 在 try 外（WaitAsync 取消不能进 finally Release）；GetOrAdd 创建的 SemaphoreSlim 不 dispose；无嵌套无死锁。
- append 后 RecordRead 用读回全文而非 Clear（Clear 会给 71 次 not_read_yet 添砖）。
- executor 层分桶不能替代工具层锁（跨轮/别名/分层泄漏三个理由），但作为同批主场景更自然、事件流更干净。
- 与消息级拦截的合并顺序：先拦截、后分桶，两者都在 `AgentLoop.cs:340` 分派点前侧（v2 review P2-13）。

## 3. 实施结构

### 问题 A 修复（v2 无字段方案）

**2a. 消息级拦截（pi review P0-1/P0-2）**
- 位置：`AgentLoop.cs:340` 分派 if/else **之前**（选项 a，pi confirm 唯一 KISS 解——FinishReason 已在 `:172` 作用域；ToolExecutionContext 穿线四跳破坏分层）。
- 条件：`response.FinishReason == MaxTokens`。EOF（流断且 provider 未发 stop_reason，`DefaultLlmClient` 兜底伪装 Complete）带内不可区分，不纳入拦截——以 Warning 留痕代替。
- 动作：拒绝本轮**全部** tool calls；**必须逐调用伪造 `ToolResult.FromError` 消息**并走 `AgentLoop.cs:357-366` 同款追加（Anthropic tool_use/tool_result 配对硬约束，否则下一轮 400 毒化会话）；**必须合成 `AgentToolStartEvent` + `AgentToolEndEvent(IsError)` 事件对**（防 live/回放不对称——LAN 双渲染坑的镜像）。
- 文案：执行层错误消息（元培拍板不走 PromptTemplate；#53 换行坑仅适用于模板化文本）。**预算注入**（元培拍板）：`BuildTruncatedToolCallMessage(request.MaxTokens)`——`AgentConfig.MaxTokens` 显式配置时文案含真实预算（"output token limit ({N} tokens)"），模型自己换算分段大小（模型对自身 tokenizer 的感知比静态字节数准，天然适配任意预算配置）；未配置时只说命中输出上限（Anthropic 通道此时实际走 adapter 的 4096 兜底，属协议内部细节，不注入猜测的数字）。分段机制指引（首写建文件、后续 append=true）恒定；不写静态字节数、不替模型做尺寸决定。
- 拦截先于权限 prompt（不就注定被拒的调用问用户）；双路径天然覆盖（parallel/serial 同一分派点）；子代理共用 AgentLoop 语义自动一致。

**2b. 静默点 Warning 日志（pi review P0-3 清单）**
- 按 1.3 清单六处加 `_logger.LogWarning`（adapter/model/args 长度；Debug 级可记原文）；`DefaultLlmClient` logger 注入转正（`LlmClientFactory` 注入链，诊断实验已验证 logger=present 可达）。

**2c. registry 空参检测（pi review Q5/P1-8）**
- `ToolRegistry.ExecuteAsync`（ParseArguments 之前）：Arguments 为空对象 && `ToolDefinition.Schema` required 非空 → 改良错误文案（"arguments object was empty; if you attempted to pass arguments they failed to be captured — re-issue"），勿走 "Tool execution failed:" 包裹前缀。
- 合法空参工具（CaptureScreen 无 required）天然豁免；恰好补上 Reason=ToolCalls 下模型坏参的文案缺口；registry 层检测提供纵深（拦任意执行路径）。

**2d. 前置引导（元培拍板，保留）**
- `FileWriteTool.Definition.Description` 与 `core-instructions.txt` 增补机制性指引（预算注入定稿后同步收敛）：大 content 单次传参会被输出预算截断；首次 `write_file(append:false)` 建文件，后续 `append:true` 追加；分段大小对照自身输出预算规划，不写静态字节数。

**2e. 首 chunk 丢 args 修复（pi review P2-10）**
- 仿 Gemini `CompositeStreamEvent`：name+arguments 同 chunk 发 `[Start, Delta]` 复合事件。

**2f. 撤临时诊断分流（pi review P0-4）**
- `DefaultLlmClient.cs` Console.Error 行删除（IPC run 下 stderr 靠近协议面）；已随工作区还原完成，正式实现按 2b 重建。

**单测**：MaxTokens 轮全拒 + 伪造结果落盘 + 合成事件；`[Start, Done]` / `[Start, Delta(残缺), Done]` 不裸 `{}`（日志断言）；空参检测文案 + CaptureScreen 豁免；首 chunk 双事件。

### 问题 B 修复（同文件串行）

- 执行器同文件分桶串行（层 1）；单测：同批两 edit 同文件串行且两改动存活、异文件/非文件工具并发不变。
- `FileReadState.NormalizeKey()`（当前不存在，现仅私有 `Path.GetFullPath`：`FileReadState.cs:15-33`） + `FileMutationGate`；FileEdit/FileWrite/FileRead 三工具接入；锁内重取与 RecordRead 语义按第 2 节。
- 注入点：三个工具构造函数（`FileReadTool.cs:20-23` / `FileWriteTool.cs:21-24` / `FileEditTool.cs:22-26`）；注册点 `BuiltInToolsExtensions.cs:54-60`、`AddBuiltInToolServices:18-28` 与 `AddBuiltInTools(IServiceProvider):81-91`。
- 单测：并行 edit 同文件、edit+write 交错、append→edit 直通、锁内取消无死锁、大小写路径同锁域、异常后下个 edit 得 not_read_yet。

### 回归与验收

- 全量单测 + lint 双绿；实弹已完成（2026-12-21，glm-5.3-flash 4096 主现场）：13KB 大写入触发 unparseable + rejecting 双 Warning 同秒成对、模型收到截断文案、按指引分段恢复成功；长恨歌文档（8.9KB 预算内一次成功 + read 后同轮并行两 edit 共存）；同文件对抗测试（单轮两 edit 两改动存活）。
- TODO.md：更新 #59 根因结论，新增"同文件工具调用串行"条目记录设计与验收。

## 4. 关键边界与不做的事

- 不追求跨进程互斥：单 Agent 内语义，外部进程修改仍靠 mtime；symlink/UNC/8.3 别名不识别（GetFullPath 局限）；非 Windows 大小写字典过锁（安全方向）。
- 不把 Arguments 改成 String 型；不加 MalformedArgumentsJson 字段（v2 裁决）。
- 不预先重构 finish_reason 同 chunk 吞 delta（等 wire capture 证据）；不把收尾管线与截断 tool call 联动。
- 不做 scheduler 层通用的"按任意参数分桶"（分层泄漏）；分桶仅识别三个文件工具。
- EofFallback 拦截不做：带内不可区分（裸 DoneEvent 伪装 Complete），用 Warning 留痕代替；某端点若持续不发 finish 帧，扩展拦截需评估系统性烧轮次风险（v2 review Q2）。