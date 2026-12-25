# SessionMemoryHook 触发节奏实弹观察（2026-12-25）

> 状态：观察报告 + 待办落地（TODO #61）。方法：在真实 chat 会话中执行约 30 个 Round 的只读长任务（读大文件 / web_search / web_fetch / 周期性检查落盘状态），全程不修改任何项目文件，通过 `~/.insighta/sessions/{id}/memories/` 的文件时间戳与内容变化推断 hook 行为。会话 `e1aac90abea1`，模型 glm-5.3-flash，CLI 默认配置（`SummaryInterval = 5 min`，`MinRoundsBeforeLlm = 3`，见 `AgentFactory.cs:153-162`）。文中行号均为 1-based（与编辑器一致）。

## 1. 触发机制回顾

`SessionMemoryHook`（`src/InsightaAI.Agent/Memory/SessionMemoryHook.cs`）有两个触发点：

- `OnAgentRoundEndedAsync`（:140）：Round ≥ `MinRoundsBeforeLlm(3)` 后每个 Round End 触发；
- `OnAgentTurnEndedAsync`（:156）：Turn End 无条件触发。

两者都走 `ExtractMemoryInBackground`（:168）→ fire-and-forget 后台任务 → `ExtractAndSaveMemoryAsync`（:200）：

1. 读 `metadata.json.UpdatedAt`，距上次更新 < 5 分钟则跳过（:208-219）；
2. 读旧 `MEMORY.md` + 最近 10 条消息，交 `ISummaryService.UpdateAsync` 做锚定增量摘要（:221-225）；
3. 摘要成功（`Success` 且内容非空白）则原子替换 `MEMORY.md` 并更新 `metadata.json`（:228-247，写盘自身仍可能失败，见 3.2）；**摘要为空 / 失败则什么都不做，静默返回**。

## 2. 实测时间线（UTC，本地 = UTC+8）

| 时刻 | 事件 | 证据 |
|---|---|---|
| 04:27:40 | Round 3 End，提取 #1 启动 | RoundEnd 触发推算 |
| 04:27:51.611 | **摘要 LLM 调用 #1 完成**，首次创建 metadata（CreatedAt == UpdatedAt） | `metadata.json` 首次快照 |
| 04:27:51+ | Round 4 End，提取 #2 启动，读 metadata 时 **#1 尚未落盘（读到 null）**，节流失效 | 竞态窗口推算 |
| 04:27:59.209 | **摘要 LLM 调用 #2 完成**，覆盖 UpdatedAt（CreatedAt 不变） | 第二次快照 |
| 04:28 ~ 04:32:59 | 约 8 次 RoundEnd 提取尝试全部被节流跳过（UpdatedAt 不变） | 检查 A：UpdatedAt 仍为 04:27:59 |
| 04:32:59 | 5 分钟窗口理论上过期 | 04:27:59 + 5 min |
| 04:33:09 ~ 04:34:54 | 窗口过期后至少 7 次 RoundEnd 提取尝试，**无一落盘**，UpdatedAt 卡在 04:27:59 | 检查 E/F/G/H 连续确认 |

## 3. 发现

### 3.1 节流竞态：LLM 摘要背靠背重复执行（已实测复现）

节流判据依赖的 `metadata.UpdatedAt` 在 **LLM 摘要完成之后**才写盘（`CreateOrUpdateMetadata` :245，晚于 :225 的 `UpdateAsync`；MEMORY.md 替换在 :237）。提取 #1 处于"LLM 调用中 / metadata 未落盘"阶段时，后续 Round 的提取读到 null（首次）或旧值，节流检查形同虚设。实测两次完整摘要相隔 **8 秒**（04:27:51 与 04:27:59），且 #2 覆盖了 #1 的产出（`MEMORY.md` 3016 → 4086 字节，#1 的版本丢失——数据无损坏但一次 LLM 调用被浪费）。

影响：连续 Round 场景（agent 长任务正是典型场景）下，每个 Round 都可能触发一次完整 LLM 摘要调用，直到某次"恰好落在窗口内"才收敛。成本模型从"每 5 分钟最多 1 次"退化为"最坏每个 Round 1 次"。

### 3.2 失败静默：重试风暴与零可观测性（已实测复现）

窗口过期后（04:32:59）至少 7 次 RoundEnd 提取尝试全部未落盘，期间主对话 LLM 正常工作。失败路径有两个静默出口：

- **后台异常**：`ExtractMemoryInBackground` 的 catch（:178-181）是全量兜底——`UpdateAsync` 抛异常，以及 `EnsureMemoryDir`（:234）、`AtomicFile.ReplaceTextAsync`（:237）、`CreateOrUpdateMetadata`（:245）的 IO/权限异常，统统只 `Debug.WriteLine`；
- **空摘要**：`Success=false` 或摘要为空白 → `if (!string.IsNullOrWhiteSpace(mergedSummary))` 不满足（:228），函数静默结束。

两个出口都不更新 `UpdatedAt`，于是**每个后续 Round 都会重新触发一次提取**，推定均到达 LLM 调用并再次失败（前置失败如读盘异常无法从外部排除，因为无日志）。实测 2 分钟内 7+ 次提取尝试无一落盘、零告警。另有一族行为不同的路径：摘要成功且 `MEMORY.md` 已替换、但 `CreateOrUpdateMetadata` 失败——记忆已更新而 `UpdatedAt` 停留旧值，节流判据持续放行，后续每 Round 重复 LLM 调用并反复覆盖 `MEMORY.md`；以及 `metadata.json` 损坏时 `LoadMetadataAsync` 返回 null 导致节流整体跳过（首次成功写入即自愈）。三者同属"节流闩锁失效"家族，实测样本无法区分具体命中哪条。这与 hermes-agent #42821 记录的 per-turn 重提取成本问题同构，但 Insighta 的形态是"失败重试无退避"。

### 3.3 每 Round 固定读盘开销（次要）

被节流跳过的每次提取仍要完整执行"读 metadata.json + JSON 反序列化"（:209），单个 Round 开销微小，但在长会话中是无谓的重复 IO。若 3.1 修复（尝试时间改记内存），此项一并消除。

### 3.4 可观测性缺口

- Skip 分支（:215）与后台失败分支（:180）均走 `Debug.WriteLine`，Release 下不可见；
- 构造函数已注入 `ILogger`（:100/:107）但只在 `EnsureMemoryDir`（:133）用过一次，Skip / 失败 / 成功路径均无结构化日志；
- 期间 `~/.insighta/logs/` 未出现当前 chat 进程的新日志文件（最新为 `_004`，LastWrite 04:05:45 UTC；当前进程 04:26:54 UTC 启动），会话级行为完全无文件级痕迹。此现象可能与进程启动路径或 sink 缓冲有关，**待排查**，与本节的 hook 级缺口独立。

## 4. 频率统计

| 指标 | 实测 | 设计预期 |
|---|---|---|
| 前 5 分钟内完整摘要 LLM 调用 | 2 次（相隔 8s） | 1 次 |
| 窗口内被节流的提取尝试 | ~8 次（各含一次读盘） | 同（可接受） |
| 窗口过期后 2 分钟内提取尝试 | 7+ 次无一落盘（推定均到达 LLM 调用）、零记录 | ≥1 次成功，或失败 1 次 + 退避 + 日志 |
| 文件日志 | 0 条 | Skip / 失败应可见 |

## 5. 业界对照

- [Shyft: Context compaction and memory tiers](https://shyft.ai/guides/agent-context-compaction-memory-tiers)：压缩应按阈值或任务边界触发而非每轮；"compact with the prompt cache in mind"。
- mem0 (hermes-pro)：`sync_turn` 提取排队到**单一后台 worker**，进行中时后续 turn 排队等待而非并发丢弃——正是 3.1 竞态的参照解法。
- [agentmemory #978](https://github.com/rohitg00/agentmemory/issues/978)：同构的"每 hook 一次 LLM 调用"成本抱怨，社区方向是节流 + 批处理。
- [hermes-agent #42821](https://github.com/NousResearch/hermes-agent/issues/42821)：per-turn 全量重发导致 O(n²) 提取成本。Insighta 的 `TakeLast(10)` 增量锚定已避开该坑，摘要内容质量本身良好（两次产出均为结构化、准确的工作状态快照）。

## 6. 改进方向（待拍板，未实施）

1. **尝试时间与成功时间分离**：提取启动即记录内存级"上次尝试时间戳"（按 session），节流判断优先用它；落盘的 `UpdatedAt` 只做跨进程恢复的兜底。消除 3.1 竞态与 3.3 读盘（同进程内不再每 Round 读 metadata）。
2. **后台提取单 worker 串行化**：`ExtractMemoryInBackground` 改为排队到单一消费任务（mem0 模式），进行中时后续触发合并/丢弃而非并发执行。
3. **失败可见 + 退避**：失败路径接 `_logger`（Warning，含异常摘要），连续失败按指数退避（如 1min/2min/4min，封顶 SummaryInterval）；`SummaryInterval` 内的 Skip 改用 Debug 级结构化日志。
4. **测试补齐**：现有 `SessionMemoryHookTests` 10 项均未覆盖节流与失败场景，补：竞态（并发触发只执行一次 LLM）、失败退避、Skip 日志。
5. **附带排查**：chat 进程 Serilog 文件日志未创建的启动路径问题（见 3.4，独立于本主题，可另立待办）。

落地条目见 `docs/TODO.md` #61。
