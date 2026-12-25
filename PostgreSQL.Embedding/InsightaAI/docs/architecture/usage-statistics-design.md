# 用量统计与 usage 命令设计（usage-statistics）

> 状态：**草案 v9**（2026-12-24 起稿、2026-12-25 实施定稿；辅助调用纳入——§3.3 由「v1 不计入」改为「v1.1 服务内注入 + 模块扩展方法」纳入（装饰器方案经元培两次拍板否决，见 §3.3 机制段），source 拍板：标题+压缩统一 `summary`、视觉 `vision`（"version" 系笔误已确认纠正）；中止归账维持待办（元培拍板暂缓，待方案想定）；辅助行聚合口径 D9 已拍板（2026-12-25：source 三值、全量纳入）。v8 见 git 历史：2026-12-23；元培评审四条落地：`llmCalls→rounds` 更名、series/top 全粒度 `cacheHitRatio`、series 桶改 `{time, 指标列}` 绘图友好宽表（ECharts/Chart.js 直绑，空桶填零保证时间轴连续）、明确 `--bucket` 缺省仅返回 totals。见 §6.2/§6.4。**v9 增补（2026-12-25，元培拍板）**：新增 `usage sources` 子命令——按 source 的 token 消耗分布，只呈现每个 source 的 token 总数与百分比，desktop 据此展现饼图（动机：summary 辅助调用零缓存、体量占比可疑，量化后作为内核优化依据）；不做 calls/rounds/cacheHit/billed 拆分（饼图单一序列，成本视角将来如需另立命令或增字段，遵守「字段只增不改」）。见 §6.1/§6.2/§6.4/§7.1。）
> Review：pi-coder 2026-12-22 一轮（**needs-changes：2 Major / 4 Minor / 3 Nit，已全部核实属实并处置**，session `d563663f894e`）+ 二轮增量复审（1 Minor / 1 Nit：`run.exit` 帧不存在改终态帧表述、「午界」笔误，**已处置**，session `b43be991136f`）。M1 Gemini 缓存解析、M2 hook fire-and-forget 语义为事实性修正；其余为契约完备性补强。
> 实弹：2026-12-23 复验通过——run（zhipu/glm-5.3-flash）落库↔读取逐位一致（8,517/65/1 round）；三窗口对账（12-22 基线 190,836/1,629/147,840 复现）；Σseries==totals；top 三维度 join + ratio 手算吻合。基线记录勘误：昨报「77 turns」系 77.47% 前缀误抄，库中 12-22 恒为 5 turn 行（turn 粒度），SQL 自 2bdf0db 起未变。
> 关联：`session-storage-sqlite-design.md`（insighta.db 与命令契约先例）、`docs/observability/observability-design.md`（实时观测栈）、`context-usage-event-design.md`（用量口径）、AGENTS.md「当前待办」#6/#8
> 需求来源：desktop 用量视图——① 一段时间内 token 用量与缓存命中数（当日 / 最近 7 天 / 自定义区间）；② 按会话、模型、项目的 Top N 用量。边界约束：desktop 不直接依赖底层存储，经 CLI 命令契约取数。

## 1. 结论先行

**可行，且方向已定：方案二（turn 结束 hook 落库 insighta.db + `insighta usage` 命令）为主路径。**
方案一（OTEL/ActivitySource 订阅）无法承载本需求，维持其现有「实时观测」定位不变。理由见 §3。

支撑可行性的事实基础（2026-12-22 代码实态）：

| 需要的维度 | 现有设施 | 位置 |
|---|---|---|
| 每轮 token 用量（含缓存命中） | `TokenUsage{InputTokens, OutputTokens, CacheHitTokens}`，AgentLoop 已按 turn 聚合（`totalUsage` 累加含 CacheHit） | `InsightaAI.LLM/Models/TokenUsage.cs`、`AgentLoop.cs:442-458` |
| turn 结束时机 | `AgentTurnEndEvent`（Completed / Failed 两路都携带 `Result.Usage`） | `AgentEvents.cs:179`、`AgentLoop.cs:470/437` |
| 会话维度 | `AgentCreationOptions.SessionId` | `Services/AgentHost/AgentCreationOptions.cs` |
| 项目维度 | `AgentCreationOptions.ProjectId`（P5 记忆项目内化已打通宿主权威解析） | 同上：44 |
| 模型维度 | `AgentCreationOptions.Model`；会话内 `/model` 切换会重建 Agent 实例，单 Agent 生命周期内模型稳定 | `ChatApplication.HandleModelSwitchAsync` |
| 落库位置 | `~/.insighta/insighta.db`（WAL）已承载 sessions / projects / mcp_oauth_credentials，手写 Microsoft.Data.Sqlite + `EnsureSchema()` 模式成熟 | `Program.cs:50-77`、`SqliteSessionStore.cs:37` |
| desktop 消费模式 | `insighta sessions list --json` / `config ... list --json` 命令契约 + `session-catalog.ts` spawn 模式，纪律明文「桌面不直读」 | `session-storage-sqlite-design.md` §1.3 |
| hook 注册点 | `AgentFactory.CreateAsync`（通道无关化后 chat / run / subagent 三链路全部经 factory，注册一次全链路生效） | `AgentFactory.cs:270-308` |

## 2. 需求与口径定义

### 2.1 功能需求

- R1 用量统计双形态：**累计值**（区间内 input / output / cacheHit token、turn 数、LLM 调用次数）+ **时序序列**（`--bucket` 分桶的时间序列，看趋势）。区间一律 `--from/--to`，CLI 无预设枚举、无互斥语义（预设的「今日 / 最近 7 天」由 desktop 计算成时间戳传入，元培拍板）。
- R2 Top N：按 session / model / project 三个维度分组（`--by`），受同一 `--from/--to` 时间窗约束（默认 10，`--limit` 可调）。
- R3 desktop 经 CLI 命令取数（JSON 契约），不读 DB、不读 JSONL。

### 2.2 统计口径（必须写死，避免重蹈「累加值当上下文大小」误读）

1. **inputTokens 是计费口径**：AgentLoop 的 turn 聚合把每一轮 LLM 请求的输入累加（每轮重发全部历史，API 逐次计费），这正是用量统计想要的口径；它≠上下文占用（后者看 `contextTokens`）。
2. **Anthropic 归一化**：`InputTokens = 非缓存输入 + cache_creation + cache_read`，`CacheHitTokens = cache_read`（`AnthropicAdapter.ParseUsage`）。cache_creation 无法单独拆出（TokenUsage 无该字段），**v1 不拆**，文档如实标注。
3. **OpenAI**：`prompt_tokens` 整体计入 input，`prompt_tokens_details.cached_tokens` 计入 cacheHit。**Gemini**：`promptTokenCount` 计入 input，`cachedContentTokenCount` 计入 cacheHit（`GeminiAdapter.ParseUsage`）——三家都有缓存命中数据，无恒 0 的适配器。
4. **cacheHit ≤ input** 恒成立（三家口径归一后均如此），缓存命中率 = cacheHit / input。
5. **失败轮照实记录**：`CreateFailedTurnEndEvent` 携带已发生的 `totalUsage`（失败前各轮真实消耗），status 标 `failed`。
6. **已知缺口（如实入档，不掩盖）**：
   - 流式响应模型未返回 usage 时记 0，与「真实 0」不可区分——AGENTS.md 待办 #8，本设计不解决但字段设计预留 `usage_present` 语义空间（见 §5 决策点 D4）。
   - 用户中止（Aborted）场景的 hook 契约未细化（待办 #6）：中止轮不产生 TurnEnd → 已完成轮次用量丢失。**v1.1 维持待办**（元培 2026-12-24 拍板暂缓，待记账方案想定后再设计；`AgentStatus.Aborted` 枚举已存在但主循环从未产出，OCE 直接冒出 RunAsync）。
7. **辅助调用行（v1.1 新增口径）**：source=`summary`/`vision` 的行按真实花费计入 tokens 总量；`turns`/`rounds` 两个指标只统计 source=`turn` 的行——辅助行 rounds 恒 1，混入即污染调用次数口径。口径细节与待拍板项见 §3.3 / D9。

## 3. 方案对比与取舍

### 3.1 方案一：ActivitySource / OTEL 订阅 —— 不采用（作为持久化路径）

- **跨进程不可订阅**：`ActivitySource` 是进程内 API，desktop（Electron）无法订阅 CLI 子进程的遥测；走 OTLP 则需要常驻 collector，desktop 场景不成立。
- **无关联维度**：LLM 层 counter 的 tag 只有 `gen_ai.adapter/system/request.model`（`LlmClientTelemetryProxy.RecordMetricsAndTags`），没有 session / project；turn 级 session 标签只存在于 `AgentEventTelemetryHook` 的 span 里。
- **无持久化形态**：Prometheus counter 生命周期 = 进程生命周期，跨进程聚合会归零（Grafana 面板为此用 `max_over_time` 的教训已在案）；OTLP→Prometheus→Grafana 是实时观测形态，做「任意历史区间查询 + Top N」是错配。
- **处置**：现有 observability 栈（tools/observability，四 Dashboard）继续承担实时可观测性；本设计不改动遥测代码。

### 3.2 方案二：turn 结束 hook 落库（推荐，本设计主体）

- 上下文齐全：AgentFactory 通道无关化后，chat / run / subagent 子会话全部经 factory 创建，`SessionId / ProjectId / Model` 在创建点一次拿齐；会话内切换模型 = 新 Agent 实例，模型维度天然按 Agent 生命周期稳定。
- 口径一致：落库值就是 `AgentTurnEndEvent.Result.Usage`——与 CLI 终端展示、desktop 事件流里 agentTurnEnd 的 usage 同源，对账成本为零。
- 粒度取舍：**turn 粒度而非 LLM 请求粒度**。请求粒度需要在 LLM 工厂加 recording 装饰器 + AsyncLocal 环境上下文传播 session/project/source，侵入 LlmClientFactory 与全部辅助调用点，收益只有「turn 内模型拆分」和「辅助调用归因」两处——前者在模型不随轮切换的现状下为零，后者由 v1.1 在装配点显式捕获解决（§3.3，无需 AsyncLocal 传播）。turn 粒度一行 hook 落一行，复杂度比低一个量级。
- 预留：行内 `source` 字段（v1 恒 `turn`）；**v1.1 起启用 `summary`/`vision`（§3.3）**——预留兑现，表结构未动。

### 3.3 辅助 LLM 调用纳入（v1.1，2026-12-24 设计定稿）

**现状事实（2026-12-24 代码核查，pi review 修正）**：标题生成与压缩摘要共用 `SummaryService`（独立 `ClientFactory` client，`response.Usage` 读出即弃）；视觉模型走 `VisionOptions.ClientFactory`（同样丢弃）；会话记忆的**增量摘要**（SessionMemoryHook → `_summaryService.UpdateAsync`，AgentFactory `EnableLlmSummary=true`）ride 带会话身份的 `SummaryService`——其 LLM 花费随主代理自动落 `source=summary` 行，无需单独接线（初次核查 grep 漏了 ISummaryService 依赖链，误判为无 LLM 调用；记忆的 FTS 检索本身仍是词法召回）。v8 预留值中的 `title` 不再使用（标题与压缩同族，统一口径）。

**机制（v1.1 实施形态，2026-12-25 元培两次拍板收敛）**：**服务内注入，不做 ILlmClient 装饰器**——装饰器方案有与 `LlmClientTelemetryProxy`（遥测装饰器）叠加的风险，「谁调用谁记账」语义更直白（元培拍板否决装饰器）。`SummaryOptions` / `VisionOptions` 各加可选字段 `UsageStore` / `SessionId` / `ProjectId`（默认 null = 不记账，向后兼容测试装配面）；记账落库逻辑以**模块自有扩展方法**实现（元培拍板「各自模块下用扩展方法扩展」）：`Context/Summary/TokenUsageExtensions.FromSummary(this SummaryOptions, …)`、`Vision/TokenUsageExtensions.FromVision(this VisionOptions, …)`，内部经 `TokenUsageRecord.FromAuxiliary(source, …)` 写行——`source=summary|vision`、`rounds=1`、status=completed、model=辅助模型标签（secondary 解析链 / 视觉模型，非主模型标签）。**表结构零改动**。

**装配点（sessionId/projectId 在装配点可得，显式捕获进 Options，不用 AsyncLocal 魔法）**：

| 调用 | 装配点 | source | 记账 |
|---|---|---|---|
| 标题 + 压缩摘要（chat：同一 SummaryService 实例传 AgentCreationOptions 与 ChatSession 标题生成） | `ChatApplication`（project 解析后 `CreateSummaryService(auth, sessionId, projectId)`） | `summary` | ✓ |
| 标题 + 压缩摘要（run 主链路：标题 awaited before exit） | `RunApplication` 主 run options 的 `CreateSummaryService(…, sessionId, projectId)` | `summary` | ✓ |
| 视觉模型（read_image 工具） | `AgentFactory` VisionOptions 构造处（per-CreateAsync，`UsageStore/SessionId/ProjectId`） | `vision` | ✓（主/子代理各自实例天然带各自会话身份） |
| 压缩摘要（chat 通道子代理：delegate 继承模板） | `CliAgentRuntime.AttachDelegationTools` 替换为**无身份实例** `CreateSummaryService(auth)` | — | ✗ 防错误归账（见下） |
| 压缩摘要（run profile 子代理） | `RunApplication.ResolveProfileAsync` 保持无身份 | — | ✗ 同上 |

**子代理边界（防错误归账）**：子代理经 `template with` 继承主代理的 SummaryService 实例——若带主会话身份，子代理压缩会记账到**主会话**（错误归账）。故 `AttachDelegationTools` 的 `delegationTemplate` 拷贝上显式替换为无身份实例（`SessionId` 空 → 服务侧防御跳过）；run profile 子代理装配点同理。**子代理压缩暂不记账是已知限制**（低频路径）；子代理视觉不受影响（VisionOptions 在 factory per-CreateAsync 装配，天然带子会话身份）。

**写入时机与失败语义**：扩展方法内同步 `await` 落库后才返回 LLM 响应（本地 SQLite 单行 insert，延迟可忽略）；**重试 attempt 逐次记账**（MaxTokens 重试的每次调用都是真实花费）；usage 缺失不伪造 0 行；`SessionId` 空防御跳过不写脏行；写失败吞掉仅 Debug 输出，辅助调用本身不受影响（统计失败 ≠ 辅助调用失败，与 hook 纪律一致）。落库用 `CancellationToken.None`（持久性语义，同 `TokenUsageRecorderAgentHook` 决策）。**无新增 flush 面**：chat 常驻进程；run 标题生成本就 awaited before exit；压缩与视觉发生在 turn 内。

**source 值拍板（2026-12-24 元培）**：标题+压缩统一 `summary`；视觉 `vision`（拍板过程中笔误 "version"，ask_user 确认纠正为 `vision`）。**source 当前枚举仅 `turn`/`summary`/`vision` 三值**（元培 2026-12-25 确认；v8 预留值中的 `title`/`memory` 不启用——记忆抽取未来若引入 LLM 届时再加值，Orchestrator TaskPlanner 亦为未来项）。

**聚合口径（D9，已拍板 2026-12-25 元培）**：「全部的数据都纳入统计」——tokens 总量含全部 source 行（真实花费原则，与 failed 轮同待遇）；`turns` = COUNT(*) WHERE source='turn'、`rounds` = SUM(rounds) WHERE source='turn'（辅助行 rounds 恒 1，混入即污染调用次数口径）。summary/top 聚合 SQL 按此加 source 过滤；命令面**不加** source 过滤/分组参数（YAGNI，需求出现再加）。

### 3.4 子代理（delegate）归账

子代理是独立 session（`ParentSessionId` 关联父会话），经同一 factory 落自己的 usage 行——**不双计**（父 turn 的 usage 只含父自身 LLM 调用）。按会话 Top N 时子会话独立成行；按项目归账时子会话与父会话同 project，自然合并。desktop 展示如需父子聚合，join `parent_session_id` 即可，属展示层逻辑。

## 4. 数据模型

沿用 insighta.db（不新建库文件），新表由 `SqliteTokenUsageStore.EnsureSchema()` 建表（`CREATE TABLE IF NOT EXISTS`，同 SqliteSessionStore 模式；存储实现坚持手写 Microsoft.Data.Sqlite，SqlSugar probe 已被拍板移除）。表名 **token_usages**（元培拍板 2026-12-22）：与库内「复数实体名词」惯例（sessions / projects / mcp_oauth_credentials）一致，且所有行均为 token 口径。

```sql
CREATE TABLE IF NOT EXISTS token_usages (
    id               TEXT PRIMARY KEY,          -- record id（Guid "N" 12 位，同 SessionRecord 惯例）
    session_id       TEXT NOT NULL,             -- 落库时快照，不随会话后续变化
    project_id       TEXT,                      -- 快照；legacy 会话无项目为 NULL（归「无项目」组）
    model            TEXT NOT NULL,             -- 用户感知的模型标签 "{provider}/{modelId}"，按此分组统计
    input_tokens     INTEGER NOT NULL,          -- 计费口径，Anthropic 含 cache_creation + cache_read
    output_tokens    INTEGER NOT NULL,
    cache_hit_tokens INTEGER NOT NULL,          -- 三适配器均有解析（Gemini 为 cachedContentTokenCount）
    rounds           INTEGER NOT NULL,
    duration_ms      INTEGER NOT NULL,
    status           TEXT NOT NULL,             -- completed | failed
    source           TEXT NOT NULL,             -- 'turn' | 'summary'（标题+压缩） | 'vision'（D9 拍板：三值枚举）
    created_at       TEXT NOT NULL              -- UTC，DateTime "O" 定长（写 DateTime.UtcNow，读 DateTime.Parse，同 sessions 表纪律）
);
CREATE INDEX IF NOT EXISTS idx_token_usages_created  ON token_usages(created_at);
CREATE INDEX IF NOT EXISTS idx_token_usages_session  ON token_usages(session_id, created_at);
CREATE INDEX IF NOT EXISTS idx_token_usages_project  ON token_usages(project_id, created_at);
```

索引取舍：v1 命令面无 `--model` 过滤，`top --by model` 是时间窗 + `GROUP BY model`，由 `idx_token_usages_created` 范围扫描承接；不建 (model, created_at) 复合索引（服务不了该查询形态）。

设计要点：

- **project_id 行内快照**而非查询期 join sessions 表：turn 时刻的项目归属即事实，会话此后改绑项目不追溯篡改历史统计；同时省掉 legacy 会话（无 ProjectId，靠路径回查）的查询期歧义（`SessionsCommand.cs:624` 的兼容逻辑不进统计路径）。
- **会话删除不级联删除用量行**（决策点 D2）：用量行不含任何正文内容，保留不影响隐私面；删除会话后 Top-by-session 该行仍参与统计：join 未命中 → `deleted=true`、title 为 null，JSON 的 `key` 恒为原始会话 id；CLI 文本表格显示本地化占位（`{id} (deleted)`）。项目删除同理（`deleted=true` + `projectName` null）。R2 的统计完整性优先于严格级联。
- **无 retention 清理（v1）**：一行 ~200B，日均百 turn 量级下年增 <10MB；retention 策略记为后续可选项。
- **无 user_id 列（决策点 D8）**：sessions 表含 user_id 并按其过滤，但用量统计是本地单用户设施；为最小 schema 显式声明单用户假设，未来多用户需求出现时再加列迁移。

## 5. 采集点实现

### 5.1 新组件

| 组件 | 位置 | 职责 |
|---|---|---|
| `SqliteTokenUsageStore` | `src/InsightaAI.Agent/Storage/Usage/` | 建表 + `AppendAsync(TokenUsageRecord)` + 聚合查询（`SummaryAsync` / `TopAsync`，SQL 下推 GROUP BY + 时间窗） |
| `TokenUsageRecorderAgentHook` | `src/InsightaAI.Agent/Hooks/` | `IFlushableAgentHook`；构造时注入身份（sessionId / projectId / modelLabel = `{provider}/{modelId}`）；`OnAgentTurnEndedAsync` 读 `context.GetEvent<AgentTurnEndEvent>().Result.Usage` 写一行；`FlushAsync()` 收束 fire-and-forget 写入 |
| `ITokenUsageStore` 抽象 | `src/InsightaAI.Agent/Storage/Usage/` | 契约与实现分离，命令层与 hook 层只依赖抽象（同 ISessionStore 纪律）；测试用临时库路径注入 |

**落点（元培拍板 2026-12-22，v6 对照实现）**：Store 与 Hook 全部吸收进 Agent 框架内部 `InsightaAI.Agent`（已直接引用 Microsoft.Data.Sqlite，`SqliteSessionStore`/`SqliteProjectStore` 与 `IAgentEventHook` 均在此程序集）。CLI 只负责：注册 `ITokenUsageStore` singleton 指向 `~/.insighta/insighta.db`、`AgentFactory` 构造并注册 hook、Run/Chat 退出路径 drain。公共收束接口 `IFlushableAgentHook : IAgentEventHook` 与 `Agent.FlushAgentEventHooksAsync()` 同在框架内，供所有 fire-and-forget 写入型 hook 复用。

命名三点一线（同 sessions ↔ SessionRecord ↔ SqliteSessionStore 惯例）：`token_usages` ↔ `TokenUsageRecord` ↔ `SqliteTokenUsageStore`；与 LLM 层 `TokenUsage`（每请求模型）同名族是有意的——record 就是 TokenUsage 的持久化形态。

### 5.2 注册与生命周期

- `AgentFactory.CreateAsync` 末尾注册 CLI 宿主构造的 `TokenUsageRecorderAgentHook`（hook 类本身在 `InsightaAI.Agent.Hooks`，store 在 `InsightaAI.Agent.Storage.Usage`）：本地 SQLite 写入无外部依赖，**不走 `INSIGHTA_TELEMETRY` 门**（该门只管 OTLP 外发）；是否提供 config 关闭项见 D5。
- **model 列是 `{provider}/{modelId}` 拼接标签（不单设 provider 列）**：不同厂商可提供同名模型（opencode 的 deepseek-v4-flash 与官方 deepseek-v4-flash），用户感知的是整体标签，按拼接值分组即可自然区分，且同为 deepseek 的用量都排在靠前位置。
  - **Provider 传递链（v6 实现修正，替换早期「按 ModelId 反查」方案）**：反查会在多 provider 同 modelId 时张冠李戴，已废弃并删除 `ResolveModelLabel`。现链路为：
    1. `ModelEntry.ProviderId`（`[JsonIgnore]`，运行时字段）在 `CliConfig.Load` 中从 `models.json` 键 `{provider}/{modelKey}` 解析填充——key 是 provider 的唯一权威来源；
    2. `AgentFactory.CreateAsync` 构造 `AgentConfig` 时写入 `Provider = options.Model.ProviderId`、`Model = options.Model.ModelId`；
    3. `AgentConfig.Provider` 为可空 additive 字段（`with` 复制自动保留），旧调用方不传时退化为仅 `modelId`；
    4. hook 在 factory 中用 `agentConfig.Provider/model` 或 `model` 构造 modelLabel，注入 `TokenUsageRecorderAgentHook`。
  - **链路核查**：`ChatApplication`（启动与 `/model` 切换）、`RunApplication`（`--model` / session model / primary_model）、子代理均经 `GetModel`/`EnsureModelUsable` 从 `Models` 字典取 entry，ProviderId 已在 Load 时填充；手工构造 `ModelEntry` 的测试场景退化为 model-only 标签，可接受。
- **写入时机与退出竞态（M2 修正，关键）**：Agent 层 turn-end hook 是 fire-and-forget（`TriggerTurnEndedHooks` → `_ = SafeInvokeHookAsync(...)`，`Agent.cs:447-462`）——hook 任务不被 await，仅触发调度先于 `yield return`。chat 常驻进程无碍；**run 是单发进程，事件流结束即退出，不处置则 SQLite 写与进程退出竞态必丢末轮行**。机制设计：
  - hook 内部对写库任务 await 完成后置完成信号，`TokenUsageRecorderAgentHook.FlushAsync()` 等待全部已触发的写入收束（内部 Task 集合 + WhenAll，零轮询）；
  - `RunApplication` 在**进程收束路径**统一 drain：终态帧（`run.completed / run.cancelled / run.failed`，`RunJsonlWriter.cs:92-95`）发出前 `await FlushAsync()`，且必须覆盖全部退出路径——RunApplication 的 4 处终态调用点（RunApplication.cs:356/370/392/411）与 transport-gone 路径（帧发不出、进程仍以 130/非零码退出，:375-420；建议 finally 语义挂点，不依赖帧发送成功）；`ChatApplication` 在会话循环退出（含异常退出路径）处同样 drain；
  - **不改 Agent.cs 的全局 fire-and-forget 纪律**（那是所有 hook 的共享语义，为单一消费者改核心契约得不偿失）；Ctrl+C 硬杀场景接受丢末轮（与 D7 已知限制同族）。
- 异常路径：写入失败由 `SafeInvokeHookAsync` 吞掉仅记日志，绝不影响主流程（统计失败 ≠ 会话失败）；FlushAsync 自身不抛。
- 竞态：多会话并行（desktop 可同时跑多个 CLI 进程）→ WAL + 默认 30s busy timeout 足够（单行 insert，写冲突概率极低，与 sessions 表同库先例）。

### 5.3 口径对齐点（实施时逐项核对）

- turn 的 Model 以 Agent 生命周期为准（factory options），不用 `AgentTurnStartEvent.Model` 二次取值（同一事实两个来源会漂移）。
- Failed 轮：`Result.Status == Failed` 时照写，status 字段区分；summary/top 默认**包含** failed 行（真实花费），`--status` 过滤暂不做（YAGNI）。
- resume 旧会话：从启用本功能后的第一个 turn 开始有数据，**历史不可回填**（messages.jsonl 无 usage 字段，TokenUsage 不落盘）——desktop UI 需对空数据期友好。

## 6. `insighta usage` 命令设计

### 6.1 命令面

```
insighta usage summary [--from <ts>] [--to <ts>] [--bucket 15min|1h|1d|1w|1mo]
                       [--project <id>] [--session <id>] [--json]
insighta usage top --by session|model|project [--from <ts>] [--to <ts>]
                   [--limit 10] [--json]
insighta usage sources [--from <ts>] [--to <ts>] [--project <id>] [--session <id>] [--json]
```

- **区间只有 `--from/--to` 一种形态**（元培拍板 v4 定名：CLI 不做预设枚举与互斥语义）。`--period today|7d` 这类预设由 desktop 侧换算成时间戳传入；CLI 缺省值 = 当日 UTC（00:00 UTC → 当前时刻），仅为终端人类用户兜底，desktop 永远显式传参。
- **时区语义（v7：桶统一 UTC）**：`--from/--to` 传纯日期（如 `2026-12-22`）按 **UTC 日界**解析——from = 当日 00:00 UTC、to = 当日 23:59:59.9999999 UTC；带时区偏移的 ISO 8601 时间戳（如 `2026-12-22T09:00:00+08:00`）按其自带偏移解析为 UTC 后查询。区间语义 **含 from、含 to**（闭区间）。本地「今日」由 desktop 先换算成 UTC 时间戳再传入。
- **`--bucket` 时序序列（元培拍板：五档）**：`15min | 1h | 1d | 1w | 1mo`。**拼写纪律**：分钟用 `min`、月用 `mo`——`m` 同时是 minute 和 month 的惯用缩写（`15m` 已把 `m` 钉死为分钟），五档共存时 `1m` 自相矛盾，一律不用。
  - **对齐点（v7 统一 UTC，避免本地时区/Julian/Unix 反复换算错误）**：`15min/1h` 对 UTC 整点/15 分边界；`1d` 对 UTC 日界 00:00；`1w` 对 **UTC ISO 周（周一 00:00）**；`1mo` 对 **UTC 自然月首日 00:00**。`series[].from/to` 均为 UTC，本地展示由 desktop 层处理。
  - **空桶填零**输出连续时间轴，desktop 免补零；桶数 < 2 时序列退化为单点，desktop 自行降级为纯 totals 展示（不视为错误）。
  - **Σseries == totals**（契约测试锁定）；月级趋势直接用 `1mo` 序列，desktop 不再自行聚合。
  - **小窗口 × 大桶的冲突策略（v4 拍板，核心原则：过滤先行、桶裁剪到窗口）**：桶是分组维度、窗口是过滤维度，两者正交——
    1. **过滤先行**：所有行先按 `[from, to]` 闭区间过滤，桶聚合只覆盖窗口内的行。窗口外的行即使落在同一桶里也不计入（例：from=00:10、to=00:50、bucket=1h，00:05 的行不计入 00:00 桶）。
    2. **按窗口裁剪**。完整桶是左闭右开区间，最后一桶包含查询终点。例如 00:10 至 00:50 查询小时桶时，只返回覆盖该区间的一个桶。短窗口若跨桶，仍按边界拆分。
    3. **终点正好是桶起点**。若有记录恰好命中 `to`，单独返回 `[to,to]`，确保它计入新桶。若没有命中且 `from < to`，省略空的零宽尾桶。单点查询 `from == to` 始终返回一个桶。
  - **SQL 分桶**。查询边界和记录时间使用同一个 `BucketOf` 表达式，分组键为 UTC 的 `yyyy-MM-dd HH:mm:ss`。
    - `15min` 将分钟向下取整到 15 的倍数，`1h` 直接截到小时。日、周、月只使用日期部分，周起点为周一，月起点为 1 日。这样能避免 SQLite 解析小数秒时把最后一个 tick 舍入到下一桶。
    - `WITH RECURSIVE` 从首桶生成到尾桶，按对应的分钟、小时、日、周或自然月推进。`LEFT JOIN` 聚合结果并将空桶填零。范围过滤直接比较定长 UTC 原文，保留全部七位小数。
    - 索引：`EXPLAIN QUERY PLAN` 实证 `created_at` B-tree 索引被 ISO 时间戳范围查询命中（`SEARCH ... USING INDEX`），分桶查询形态索引友好。
- 时间解析复用项目内已有的 DateTime 解析习惯（`DateTime "O"` / ISO 8601）；非法输入 exit code + stderr（变更类子命令信号惯例，`--json` 仅供成功投影）。
- 文本模式：Spectre 表格（人类消费）；`--json`：机读契约，desktop 只消费 JSON。

### 6.2 JSON 契约（camelCase，Version 信封，同 ProjectsJsonDocument 模式）

```jsonc
// summary（--bucket 未指定时无 series 字段）
{ "version": 1,
  "range": { "from": "...", "to": "..." },
  "totals": { "inputTokens": 0, "outputTokens": 0, "cacheHitTokens": 0,
              "cacheHitRatio": 0.0, "turns": 0, "rounds": 0 },
  "series": [ { "time": "2026-12-22T08:00:00.0000000Z", "inputTokens": 0, "outputTokens": 0,
                "cacheHitTokens": 0, "cacheHitRatio": 0.0, "turns": 0, "rounds": 0 } ] }

// top --by session（join sessions 表取 title 投影；model 取用量行 MIN(t.model) 快照——与 --by model
// 分组口径一致，且会话删除后不丢。deleted=true：关联表存在但 LEFT JOIN 未命中（已删除）；
// 降级路径（sessions 表不存在）deleted=false。title 为 null 时不回退 id——key 恒为原始 id；
// JSON 中 null 字段直接省略输出（WhenWritingNull），desktop 以字段缺席理解 null）
{ "version": 1, "dimension": "session",
  "items": [ { "key": "<sessionId>", "title": "...", "model": "...",
               "inputTokens": 0, "outputTokens": 0, "cacheHitTokens": 0,
               "cacheHitRatio": 0.0, "turns": 0, "deleted": false } ] }
// --by project：key=projectId，关联到项目时另含 projectName；同上 deleted
// --by model：key=model 字符串，deleted 恒为 false（非可空 bool，wire 上不省略）

// sources（v9 增补，desktop 饼图直绑形态）：tokens = input+output 总量，
// share = tokens / totalTokens（四舍五入 4 位）；排序 tokens 降序、并列按 source 字典序；
// totalTokens = Σitems.tokens；区间无数据时 items 为空数组、totalTokens = 0。
// source 三值见 §3.3/D9（turn | summary | vision；含 failed 行——成本已发生，不过滤 status）。
{ "version": 1,
  "range": { "from": "...", "to": "..." },
  "totalTokens": 0,
  "items": [ { "source": "turn", "tokens": 0, "share": 0.0 },
             { "source": "summary", "tokens": 0, "share": 0.0 } ] }
```

- **`rounds`**（v8 更名，原 `llmCalls`）：主循环每个 round 恰好一次主模型 LLM 调用，turn 行的 rounds 字段即调用次数——turn 粒度不丢调用次数（元培关切）；**辅助调用次数不在 rounds 口径**（v1.1：rounds 只数 source=`turn` 行，§3.3/D9）。v8 起 JSON 直接暴露 `rounds`，与 CLI 文本/库表列名一致，desktop 不需要维护两套名词。
- **series 桶形态（v8，绘图友好）**：每桶 `{time, inputTokens, outputTokens, cacheHitTokens, cacheHitRatio, turns, rounds}`——`time` 为桶起点 ISO UTC（15min 档输出 00:00/00:15/00:30 连续桶）。这是主流图表库的直接绑定形态：ECharts `dataset.source`（dimensions: time + 指标列）或 Chart.js `parsing.yAxisKey` 宽表，input/output/cache 三列天然支持堆叠柱状/叠加折线；桶终点由 time + 档位推导，不重复输出 `to`。
- series 各桶求和恒等于 totals（自洽断言），desktop 的趋势图与数字卡永远对得上账；首尾桶裁剪到查询窗口，中间桶为完整桶边界；空桶填零保证时间轴连续可绘。
- 排序键 = input + output 总量（缓存命中是 input 子集不重复计）；并列按 key 字典序稳定排序。
- 字段只增不改：desktop 契约纪律（messageCount 教训）——新增字段可，改名/删除需过 desktop 对齐。`llmCalls→rounds`、series `from/to→time` 属 v8 契约首次发布前的更名（desktop 尚未消费），此后遵循本纪律。

### 6.3 desktop 侧集成点（另库实施，本文只圈边界）

- `packages/backend/src/insighta/usage-catalog.ts`：spawn `insighta usage ... --json`，与 `session-catalog.ts` 同构；IPC 通道走 `CHANNEL_TABLE` 四处同步纪律（INDEX.md 硬约束）。
- renderer 用量视图：totals 卡片 + `--bucket` 序列趋势图 + 三个 Top N 表；数据全部来自命令契约，desktop 零 SQLite / 零 JSONL 访问。
- 工作分支与实施节奏由 desktop 仓排期，主库只保证命令契约先行。

### 6.4 PR-2 实现映射（命令层，对照 PR-1 已落地的 store 契约）

命令层只做「解析/投影/输出」，聚合逻辑全部复用 `ITokenUsageStore`（PR-1 已实现 `SummaryAsync` / `TopAsync`，不重写 SQL）。

- **注册**：`UsageCommand` 类（构造器接 `IServiceScopeFactory`），`Program.cs` 注册 `rootCommand.AddCommand(UsageCommand.Create(scopeFactory))`；`--json` 输出选项与 `SessionsCommand` 同构（camelCase / `WriteIndented` / `UnsafeRelaxedJsonEscaping` / ignore null）。
- **时间解析**：`--from/--to` 纯日期（`yyyy-MM-dd`）按 UTC 日界解析（from=00:00:00Z、to=23:59:59.9999999Z）；其余输入经 `DateTimeOffset.TryParse` + `AssumeUniversal|AdjustToUniversal`——无偏移时间戳（`2026-12-22T09:00:00`）按 **UTC** 解释（不静默落本机时区），带显式偏移的按其偏移换算；非法输入 → stderr + exit 1（`--json` 只用于成功投影）。缺省：from=当日 UTC 00:00、to=当前 UTC 时刻。
- **summary**：`--project/--session` 直接传 `SummaryAsync` 同名过滤参数；`--bucket` 字符串原样传（`15min|1h|1d|1w|1mo`，store 内做白名单校验）；结果投影为 §6.2 JSON 信封（totals / series / top items 均带 `cacheHitRatio`）；文本模式用 Spectre 表格输出 totals + 序列（`--bucket` 未指定时只输出 totals）。`Σseries == totals` 由 store 查询结构保证，命令层不重复计算。
- **top**：`--by` 三值映射 store 的 dimension `session|model|project`，`--limit` 默认 10 传 `TopAsync`。**join 实现在 store 侧**（v6 修订，替换早期「命令层经 ISessionStore/IProjectStore join」方案——ISessionStore 不进公共容器，且同库同文件直接 SQL join 更简单）：`TopAsync` 按维度 `LEFT JOIN sessions/projects` 取 title / name，列别名 `join_title/join_model`，另取 `join_hit = (s.id IS NOT NULL)`（关联表命中判据，不靠 model 是否为 null 反推）；session 维度的 `model` 取用量行 `MIN(t.model)` 快照（不再拼 `{provider}/{model}` 当前值——与 `--by model` 分组口径一致，会话删除后不丢；MIN 使跨 /model 切换会话的取值确定而非任意行）；读取用 `GetOrdinal` 不依赖列序。**缺 join 表时降级**为无 join 查询（`TableExistsAsync` 检查 sqlite_master——临时库/旧库只有 token_usages 也能跑），title/name 为 null、`deleted` 恒 false（无表可关联 ≠ 已删除）、model 仍取 MIN(t.model)。`deleted` = join 表存在但未命中（会话/项目已删除）；title/projectName 为裸值或 null（null 即 wire 上省略字段），**不塞占位符**——占位符随语言变、desktop 无法判定，JSON 的 `key` 恒为原始 id（会话未命名 `title` 也为 null，看 `deleted` 区分）。CLI 文本表格对 `deleted` 行显示本地化占位（`{0} (deleted)` / `{0}（已删除）`，`UsageDeletedRowFormat`）。
  - 输出 JSON 信封 `{version, dimension, items}`；文本模式 Spectre 表格。
- **sources（v9 增补）**：`--from/--to/--project/--session` 语义与 summary 相同；store 层 `SourcesAsync`（GROUP BY source，`SUM(input)+SUM(output)` 单列聚合，tokens 降序、并列按 source 字典序）——store 只给原始聚合，`share = tokens / totalTokens` 由命令层投影派生（四舍五入 4 位）。文本模式 Spectre 表格三列（Source / Tokens / Share %）；JSON 信封 `{version, range, totalTokens, items[{source, tokens, share}]}`，desktop 饼图直绑 `items`。**拍板边界**：不做 calls/rounds/cacheHitRatio/billed 拆分（元培 2026-12-25：饼图单一序列；成本视角将来如需，走「字段只增不改」另议）。
- **测试（已兑现清单，PR-2 处置 commit 起生效）**：
  - 命令契约（`UsageCommandTests`，Cli.Tests）：temp 库 + 注入 store——JSON 信封 version、camelCase 字段名、`Σseries == totals`、top 三维度 join 投影（session 的 title/model、project 的 projectName、model 无 join 字段）、无偏移时间解析、并列排序、标题回退、方括号渲染、非法 bucket/维度/limit/时间/区间倒置一律 exit 1 + stderr。
  - 落库链（`FlushAgentEventHooksTests`，Agent.Tests）：`FlushAgentEventHooksAsync` no-op / drain 调用 / 单 hook 异常隔离。
  - 标签装配（`ModelLabelAssemblyTests`，Cli.Tests）：`CliConfig.LoadFrom` 按 models.json key 填 ProviderId（多厂商同 model_id 判别）、畸形 key（无斜杠/空段）跳过不崩；`BuildModelLabel` 拼 `{provider}/{modelId}`、缺 provider 退化裸 modelId、空 model 拒绝。
  - store 层（`SqliteTokenUsageStoreTests` / `UsageBucketBoundaryTests` / `TokenUsageRecorderAgentHookTests`，Agent.Tests）：见 §7.1。
  - 禁止写真实 `~/.insighta/insighta.db`；全部临时库 GUID 命名并清理 `.db/-wal/-shm`。

## 7. 测试与验收

### 7.1 单元测试（强制临时数据库）

**测试纪律（PR-1 起执行）**：所有涉及 `SqliteTokenUsageStore` / `TokenUsageRecorderAgentHook` 的测试必须使用临时数据库文件（如 `Path.Combine(Path.GetTempPath(), $"usage-test-{Guid.NewGuid():N}.db")`），测试结束在 `finally` 中删除 `.db` 以及 SQLite 可能产生的 `.db-wal` / `.db-shm` 旁文件。**禁止测试写入真实 `~/.insighta/insighta.db`**（避免污染用户数据、并发跑测试互相干扰）。建议封装 `TempUsageDatabase : IDisposable` 测试夹具统一创建/清理。

- `SqliteTokenUsageStore`：temp 库建表；Append/Summary/Top/Sources 的时间窗边界（UTC 存储换算）、分组正确性、空库/无项目 NULL 分组、Top by session/model/project 排序与并列稳定性、Sources 按 source 分组聚合与排序稳定性、scope（project/session）过滤。
- `TokenUsageRecorderAgentHook`：Completed/Failed 两路各写一行且字段正确；写库失败仅记录日志不抛；`FlushAsync` 收束语义（turn-end 触发后立即 flush，断言写入不丢）；flush 幂等（多次调用安全）。
- `Agent.FlushAgentEventHooksAsync`：遍历 `IFlushableAgentHook`；单个 hook 异常不影响其余 hook；无 flushable hook 时是 no-op。
- `AgentFactory` 模型标签装配：`ModelEntry.ProviderId` 已填充时 hook 写 `{provider}/{modelId}`；无 ProviderId 时退化为 `modelId`；不得按 ModelId 反查 provider（多厂商同 modelId 判别用例）。
- `CliConfig` 加载：`models.json` 各 key 的 provider 部分被写入 `ModelEntry.ProviderId`；非法/缺 `/` 的 key 不填充。
- 判别性用例：`--bucket` 非法值（如 `7m`、`1m` 歧义拼写）报错；`top` 缺 `--by` 报错；纯日期 `--from/--to` 的 UTC 日界换算断言；**Σseries == totals 自洽断言**；空桶填零与首尾不满桶（部分覆盖）断言；缺省区间 = 当日断言。
- 五档桶专项：`1w` 跨周（UTC 周日/周一边界）断言；`1mo` 跨月与闰年 2 月断言；`15min/1h` 精确到 tick 的边界断言（桶起点归属）；空库/单桶退化断言；`created_at` 范围查询的 EXPLAIN QUERY PLAN 索引命中断言；**桶边界不受本机时区影响**断言（进程 TZ 变化或固定 UTC 期望）。
- **小窗口撞桶专项**：窗口窄于桶（如 40min 窗口 + 1h 桶）→ 单桶 + 裁剪后的 from/to + 只计窗口内行（窗口外同行不计）断言；跨桶窗口首尾裁剪、中间完整断言；窄窗口下 Σseries == totals 断言。
- **辅助调用记账（v1.1）**：`FromSummary` / `FromVision` 扩展方法——每次 CompleteAsync（含重试 attempt）写一行且 source/rounds=1/model 标签正确；无 usage 的响应不伪造 0 行；SessionId 空防御跳过；写库失败吞掉且 LLM 响应正常返回；`CancellationToken.None` 落库不随调用取消弃写。
- **聚合口径（v1.1，D9 用例锁定）**：混入 source=summary/vision 行后——tokens 总量含辅助行、`turns`/`rounds` 不含（只数 source='turn'）；series 各桶同样口径；Σseries == totals 自洽在混合 source 下仍成立。

### 7.2 实弹验收

- `insighta chat` 真实一轮（有工具调用、≥2 round）→ `insighta usage summary --from/--to 今日 --json` 的 tokens 与终端 EventRenderer 显示值对账一致；rounds 与实际主模型调用次数一致；cacheHit 与模型缓存行为吻合（Anthropic / Gemini 主模型 > 0）。
- `insighta run` 一轮 → 同样落行（验证 run 通道经 factory 生效），且**进程退出后行不丢**（M2 实弹核心项）。
- delegate 一轮 → 父、子两个 session 各有行；子会话用量经 `token_usages.session_id` join `sessions.parent_session_id` 可关联到父会话。
- **辅助调用（v1.1）**：真实触发一次标题生成（新会话首问）+ 一次视觉调用（read_image）→ `token_usages` 出现 source=summary / source=vision 行，model 为 secondary/视觉模型标签；`insighta usage summary` 的 turns/rounds 不因辅助行膨胀、tokens 含辅助花费。压缩摘要行可在触发 Level 2/3 压缩的会话中补验（非必须，扩展方法机制与标题同行覆盖）。
- CLI 更新部署走 install-tool.ps1 后实弹（装配缺口单测验不出，纪律）。

**v1.1 实弹记录（2026-12-25，UsageStore 注入修复后全链 PASS）**：① vision 行落库（`zhipu/glm-4.5v`，500/30/1 round）；② summary 行落库（标题生成触发，10/20）；③ `usage summary --from/--to` 与手工 SQL 对账吻合 D9 口径（tokens 三列含辅助行、turns/rounds 只数 turn）；④ SummaryService MaxTokens 重试逐次记账实证（2 attempt → 2 行）。**过程中发现并修复 ChatApplication/RunApplication 手动 new CliAgentRuntime 漏传 ITokenUsageStore 的装配缺口**（`_usageStore` 恒 null → FromSummary 防御跳过 → summary 行缺失）——验证「装配缺口单测验不出」纪律的再次应验。残余已知缺口：Chat/Run 装配传递链无单测锁定（构造参数 → runtime → options），靠本节实弹记录背书；子代理压缩不记账（身份隔离决策，见 §3.3）。

## 8. 决策点汇总

> **2026-12-22 元培拍板**：D1 = turn 级（按 turn 统计可接受，调用次数不是重点、token 才是）；统计方向收束为——区间统一 `--from/--to`（v4 定名，desktop 侧换算预设，CLI 无互斥语义）、summary 双形态（累计 + `--bucket` 时序序列）、top 加 `--by` 分组受时间窗约束；小窗口撞桶策略 = 过滤先行 + 桶序列裁剪到窗口（§6.1）；**v7：桶与区间统一 UTC 对齐，本地展示交给 desktop**（§6.1/D3）。§6 契约已按此更新。

| # | 决策 | 状态/结论 |
|---|---|---|
| D1 | 采集粒度 turn vs LLM 请求 | **已拍板：turn**（§3.2 框架；rounds 字段保留主循环调用次数） |
| D2 | 会话删除是否级联删用量行 | **不级联**（保留统计完整性）；Top 对已删除行给 `deleted=true` + 裸 id，CLI 文本显示 `{id} (deleted)` |
| D3 | 「当日」日界 | **UTC**；CLI 仅作缺省兜底（desktop 显式传 UTC 时间戳），DB 存 UTC；桶也统一 UTC 对齐 |
| D4 | usage 缺失（流式未返回）记 0 的不可区分问题 | v1 **维持 0 并文档标注**，与待办 #8 联动后续解决 |
| D5 | 是否提供 config 关闭项（如 `usage_tracking`） | **默认开、暂不暴露开关**（本地写入无隐私外发面；有需求再加） |
| D6 | 辅助调用（标题/摘要/记忆/视觉） | **v1.1 纳入**（§3.3）：标题+压缩统一 `summary`、视觉 `vision`；记忆增量摘要 rides SummaryService 随主代理落 summary 行（无需单独接线）；title 不再单独设值 |
| D7 | Aborted 轮丢失 | 与待办 #6 一并处理，v1 记已知限制；**v1.1 维持待办**（元培 2026-12-24 拍板暂缓，待方案想定） |
| D8 | token_usages 是否加 user_id 列 | **不加**，显式声明单用户假设（§4 要点）；多用户需求出现再加列迁移 |
| D9 | 辅助行聚合口径 | **已拍板（2026-12-25 元培）**：source 三值枚举 `turn/summary/vision`，全部数据纳入统计——tokens 总量含全部 source；`turns`/`rounds` 只数 source='turn'（§3.3）；summary/top SQL 加 source 过滤 |

## 9. 实施切分（建议两个 PR，均走新分支）

1. **主库 PR-1**：TokenUsage 落库链路——Agent 框架内的 `ITokenUsageStore/SqliteTokenUsageStore`（`Storage/Usage/`）+ `TokenUsageRecorderAgentHook`（`Hooks/`，含 `FlushAsync`）+ 宿主传 `{provider}/{modelId}` 标签 + factory 注册 + **RunApplication / ChatApplication 退出 drain 点** + 单测；不动命令面。
2. **主库 PR-2**：`usage` 命令 + CliStrings 双语资源 + 契约测试 + AGENTS.md 增补。
3. **desktop 侧**：usage-catalog + IPC 通道 + UI（独立排期，消费 PR-2 契约）。
4. **主库 PR-3（v1.1，分支 `feat/token-usage-coverage`）**：辅助调用纳入——`SummaryOptions`/`VisionOptions` 记账字段 + 模块扩展方法（`FromSummary`/`FromVision`）+ 装配点接线（ChatApplication / RunApplication 主链路 / AgentFactory VisionOptions；子代理模板替换无身份实例）+ store 聚合 source 过滤（D9 口径）+ §7.1 新增用例。④中止归账维持待办，**不进本 PR**。
