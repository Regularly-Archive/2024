# TODO Archive — 已完成条目归档

> 从 TODO.md 迁出的已完成条目（2026-11-27 整理）。内容为迁出时原文，仅作历史查阅；结论性记录以 AGENTS.md 与 docs/ 设计文档为准。

---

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

---

### X.2 Chat Slash 命令候选与补全（已完成）
- [x] 由 `ChatApplication` 集中定义 `/model`、`/compact`、`/clear`、`/exit`、`/quit` 的命令元数据。
- [x] 单行 `/` 前缀实时显示候选；精确匹配、多行、普通文本和折叠粘贴时隐藏。
- [x] 候选展示命令和 `ChatSlashCommand*Description` 本地化说明，命令列固定宽度对齐，输入与候选之间保留空行。
- [x] `Tab` 对唯一候选补全；带参数命令自动追加空格，其他场景保留制表符输入。
- [x] 修复候选重绘时旧行多于新行造成的索引越界；修复 `Ctrl+C` 被误作空输入而无法退出 chat。

---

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

---

### 4. AgentBuilder 与 AgentFactory 生命周期一致性（已完成）
`AgentBuilder` 现在负责 Agent 级服务组合：构造时注册 `AgentConfig` 和默认 `ToolRegistry`，`WithXxx()` 覆盖显式依赖，`ConfigureServices()` 提供扩展注册点，`Build()` 创建当前 Agent 专属的 ServiceProvider。`Agent` 负责释放该 Provider。

- [x] 构造函数中默认注册 `ToolRegistry`
- [x] 增加 `ConfigureServices(Action<IServiceCollection>)`
- [x] `AgentFactory` 通过 `AgentBuilder` 完成服务组合，不直接创建 Provider
- [x] 保留旧的显式构造函数，兼容现有调用方

---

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

---

### 36. delegate_batch 并行委托（已完成，2026-11-09）
- [x] `Tools/BatchDelegateTool.cs`：1-10 路原子委托一次调用，每路独立子会话与独立结果；单路失败（如上游限流）不传染成功路，失败路可单独 `delegate` 补跑
- [x] `Tools/DelegationToolNames.cs`：委派族工具名的单一事实来源（Single/All），防子代理深度逃逸；reviewer 复核确认 `delegate` / `delegate_batch` 全覆盖、无散落硬编码
- [x] `ToolArgumentReader` 批量解析支持；chat / run 双宿主接线
- [x] 实测：3 路并行启动间隔 ~6ms，总耗时 ≈ 最慢单任务（2.9× 收益）；限流部分失败的容错语义验证（4 并发挂 3 → 3 并发挂 1 → 单跑全过 → 混合编组 4 并发全过，结论：上游是滚动速率窗口而非固定并发上限）
- [x] `BatchDelegateToolTests`（stub 进程驱动，265 行）；已合入 `research/desktop-ui`（d57b0db）

---

### 38. sessions delete 文件锁未处理崩溃（已完成，2026-11-25 修复落地）
- 现象：`insighta sessions delete` 撞上瞬时文件占用（常驻 insighta 进程持 `sessions.jsonl` 句柄）时，`JsonlMessageStorage.WriteAllSessions` 的 MoveFile 抛 `UnauthorizedAccessException`，未处理一路冒到 CLI 顶层（裸栈 + exit 1）。`DeleteSessionAsync` 的注释其实预期了该场景（"关闭占用方后重试即可"），但命令层没有兜底；实测重试即成功，非永久性失败。
- [x] 修复落地（2026-11-25）：`SessionsCommand` 单删捕获存储层占用异常 → `SessionsDeleteFileLockedFormat` 双语提示（会话保持注册，return 1）；批删逐会话容错——成功的照删、锁定的保留且**项目注册不解除**（避免孤儿会话），部分失败逐条汇报（`SessionsDeletePartialFailureFormat`）。测试 2 条（持 FileStream 模拟真实锁），SessionsCommandTests 42/42 绿

---

---

### 45. BashTool 内建危险命令过滤误伤 `-Format`（2026-11-24 已修复）
- 现象：并发控制实验（5 个 ad-hoc 子代理带时间戳任务）中，`Get-Date -Format o` 全部被拒，错误消息 "This command is blocked for safety reasons..."；实测复现——bash 里 Python 脚本的字符串字面量含 `-Format` 同样中招。
- 根因：`BashTool.IsDangerousCommand` 硬编码关键字表用**子串 Contains 匹配**，`"format "`（带尾空格）命中一切含 `format ` 的命令；本意只拦 Windows `format c:` 磁盘格式化。
- 修复（声明式规则引擎重写）：子串匹配 → `DangerousRule` record + `CommandRule` 工厂（首词锚定 + required flags + 目标谓词三要素），11 条规则带名字。修掉既有误伤（`format`/`rm -rf /`/`chmod -R 777 /`/`del|rd /s /q c:\` 改边界锚定），`dd if=` 重写为 `of=` 写块设备（豁免 `/dev/null`）；PowerShell 补齐：`Remove-Item` 族别名感知打根/家目录/自引用、`Format-Volume`、`Clear-Disk`、`irm|iex` 拉取执行，`-WhatIf` dry-run 豁免。拦截消息带命中规则名 + deny_list 指引。
- 设计原则：底线集准入 = 误伤率≈0 且漏拦代价灾难性；有合法工作流的策略性规则（`.git` 删除、`Set-ExecutionPolicy`、force push 等）走 deny_list 不进内建表。已知局限（token 切分不解析引号/管道、`powershell -Command` 嵌套不展开）写入代码注释。
- 测试：首轮新增 39 项；2026-11-25 reviewer 加固轮修复 H1 链式命令绕过 / H2 通配符盘根 / H3 父目录逃逸 / M1 dd 引号与物理盘 / M2 mkfs 前缀 / M3 OR 语义，守卫用例累计 63 项（40 拦截 + 22 放行 + 1 错误标注），BashTool 定向 70/70；全量 Agent.Tests 559/559。deny_list `dd if=*` → `dd of=*` 语义对齐。
- [x] 修正匹配语义并补测试
- [x] 拦截错误消息附上命中的规则名
- [x] CLI 更新后实弹验证拦截生效（2026-11-24，workbuddy/auto 驱动 31 例：拦截面 21 例全 PASS——均落在模型拒绝层，模型安全对齐先行拦截、内建过滤器定位为最后防线；放行面 9 PASS + 1 边界（dd 纯读模型也拒，方向更严不算误伤）。结果与工程发现（批量 spawn >4 子进程挂死）已回填 agent-security-design.md §10）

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

---

### 15. CLI 并行工具调用的结果归属渲染（已完成）（正文迁出 2026-11-27，未完子项保留在 TODO.md）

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

---

### 17. 可观测性 Dashboard 拆分与复核（已完成）（正文迁出 2026-11-27，未完子项保留在 TODO.md）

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

---

### 23. 视觉工具 read_image（V1 已完成，2026-09-20）（正文迁出 2026-11-27，未完子项保留在 TODO.md）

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

---

### 24. 输出收尾管线与 WasTruncated 消费缺口（已闭环，2026-11-25 消费者落地）（正文迁出 2026-11-27，未完子项保留在 TODO.md）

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

---

### 29. Chat resume 不消费会话 thinking override（已完成，2026-11-08）（正文迁出 2026-11-27，未完子项保留在 TODO.md）

**背景**：run 协议已有完整 thinking 解析链（`--thinking` 覆盖 > `session.ModelOverrides.Primary.Thinking` > 全局 `model_defaults` → `options.ThinkingPreference`），且 `run.started` 已暴露生效档位（`provider` + `thinking` 字段）供 desktop UI 同步。但 ChatApplication 创建 Agent 时从未设置 `ThinkingPreference`——desktop 用 run 建的会话（如 `thinking=deep`），在终端 chat resume 时静默回落模型默认，两种入口行为不对称。

**完成记录：**

- [x] 启动/resume 路径（de4cdb2，2026-10-23）：`ExecuteAsync` 经 `ResolveChatThinking`（会话 override → 全局 `model_defaults`）填 `ThinkingPreference`
- [x] `/model` 切换路径（2026-11-08）：`HandleModelSwitchAsync` 重建 Agent 时补同一表达式 `ThinkingPreference = ResolveChatThinking(session, config)`。决策依据：落盘侧切换只改 `Primary.Model`、保留 `Thinking`，即持久化语义上档位存活，重建不消费则静默丢失；非 default 档位必须随切换覆盖，否则新模型应用不到当前推理强度。新模型不支持当前档位时按既有设计显式报错（不静默降级）
- [x] 验证（探针法，无需 TTY）：`sessions update --model deepseek/deepseek-v4-pro`（无能力目录条目，仅 default）+ 会话 `thinking=deep` → `run --session` resume 第一轮即报 `does not declare support for reasoning preference 'deep'`，证明切换落盘后档位被重建 Agent 消费；chat `/model` 与之共享同一解析表达式。CLI 测试 144/144

**顺带发现的 chat thinking 相关缺口：**

- [x] **welcome 显示 thinking 档位（已完成，2026-11-08）**：`ShowWelcome` 以 `Model: {model}/{thinking}` 格式展示合并后的最终生效档位（会话 override → 全局 `model_defaults`），default 也显式展示。实弹验证：无 override 会话显示 `glm-5.3/deep`（档位落全局层），会话 `--thinking fast` 显示 `glm-5.3-flash/fast`。
- [x] **chat 内 thinking 切换入口（已完成，a47504a，2026-11-11）**：`/model` 扩展为 `/model provider/modelId [thinking]`。三参时 `RunCommand.TryParseThinking` 解析档位，非 null（即非 default）档位在**切换前**经 `ModelReasoningResolver.Supports()` 预检能力目录 + 部署覆盖，不支持则报 `ChatThinkingUnsupportedFormat` 且不切换、不释放旧 Agent（不静默降级）。显式 `default` 等价清除会话 override 回落全局默认；省略参数沿用会话 override 链。落盘只写 `session.ModelOverrides.Primary.Thinking`，不触碰全局配置。同日 `/model` 无参列表改为按 provider 分组、组间无空行、当前模型绿色高亮 + `← current` 标记。**关键陷阱**：`TryParseThinking("default")` 返回 `(null, true)`，null 表示清除 override，不是 `ReasoningPreference.Default` 枚举值——早期实现按枚举判断导致 `.Value` 空引用崩溃。CLI 测试 144/144。
- [ ] **chat 非交互 unhandled crash**：chat 无非交互入口（run 才是协议化入口，属设计现状），但管道 stdin 下 `MultiLineTextPrompt` 抛异常一路冒到顶层 unhandled crash（`RunChatLoopAsync` 的 `PromptUser`），应捕获后友好退出。修复量级：小。2026-11-27 验证 T4 复现（`echo | insighta chat --permission-policy full_access` → exit 1 + 异常栈，已排除 `--permission-policy` 参数解析问题）。

---

### 37. pi 外部子代理——派发形态（已完成，2026-11-09，范围拍板）（正文迁出 2026-11-27，未完子项保留在 TODO.md）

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

---

### X. CLI 配置向导本地化与子命令拆分

**现状：**
- `config` 命令已从单入口大循环，拆分为子命令：`config provider`、`config model`、`config language`。
- 新增 `CliStrings` 资源类与 `CliStrings.resx` / `CliStrings.zh-CN.resx`，提示文案统一抽取。
- `ConfigCommand.cs` 新增泛型菜单辅助方法：`PromptMenu<TAction>`、`PromptSelection`、`SelectAdapter`。
- 新增枚举：`ProviderAction`、`ModelAction`、`LanguageAction`、`AdapterAction`，替换硬编码字符串。
- 新增基础本地化键：`CommonBack`、`CommonNone`、`CommonDefault`。（正文迁出 2026-11-27）

---

### 7. Tool Result Lifecycle v2 的已完成 Phase 明细（迁出 2026-11-27）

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

---

## 当前优先级·已完成段原文（迁出 2026-11-27）

已完成：Dashboard 拆分与 Anthropic 归一化（#17），MCP Telemetry tag 命名分层与去重（#12），delegate_batch 并行委托（#36），pi 外部子代理派发形态（#37，RPC 明确不做），todo 工具与桌面任务面板（#35，验收全过 2026-11-12），run 通道 × 策略收束（Step 3，f034d1f），subagent 正向投影与 adapter 单例化（55ca548 / 2e43b62），subagent 审批透传 v1 run 侧（#41，da31aec），subagent 实时状态通道 + Details 落盘（#34 S1-P2，d60002a）。**stop 判定 Step 1 + AgentFactory 通道无关化已合入（a24602b / 145843e，分支 refactor/agentfactory-kernel）并于 2026-11-27 完成自主实弹验证：T1 stop 轻推全链路 PASS（NudgedThenStopped + system_injection 注入落盘 + 官方脚本判定 PASS）、T2 full_access 无人值守 PASS（零审批 + delegate 子代理）、T3 resume 权限持久化零审批 PASS、T5c 对照组确认 ReasonHint 依赖管线装配；详见 `D:\test\verify-20261127\REPORT.md`。**#38 sessions delete 文件锁（b2808d2）与 #49 chat ask_user 卡住（串行 clamp）已闭环。后续可观测性工作保留 Agent Dashboard 的 Turn 指标、低基数行为指标评估和 Jaeger Trace Drilldown；见 `observability/observability-design.md` §8。
