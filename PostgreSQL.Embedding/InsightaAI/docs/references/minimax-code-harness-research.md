# MiniMax Code Harness 调研：上下文管理与多智能体协同

> 调研日期：2026-12-15
> 材料：arXiv 论文 [2612.13801](https://arxiv.org/abs/2612.13801)（MiniMax Code: Harness Engineering for Agent Efficiency）+ 开源仓库 [MiniMax-AI/minimax-code](https://github.com/MiniMax-AI/minimax-code)（MIT，TypeScript monorepo，本地镜像 `C:\Users\Administrator\temp\mmcode`）
> 关联文档：`docs/references/claude-code-analysis.md`、`docs/references/dynamic-subagent-designs.md`

---

## TL;DR

- **论文核心**：同一 checkpoint 在 8 个 harness 上跑 230 任务，分数趋同（差 1.31pt）但 token 成本差 2.8 倍——harness 决定"每单任务花多少钱"，是独立于模型能力的工程杠杆。
- **上下文管理三板斧**：工具声明延迟加载（省 44% 成本）、compaction 窗口字节冻结（未缓存输入降 95.9%）、工具输出熔断（64KiB → 2KiB 预览）。
- **多智能体协同**：不做 handoff，做**深度锁死的 hub-and-spoke**（中枢委托 → 任务回报 → 中枢验证），配合"触发源协议"（user / task_report / cron / self_reminder 各有一套行为规范）。
- **触发管道**：cron 定时任务（.md 声明式 + 活跃时段 + IM 投递）、IM 入站（飞书/Telegram/Slack 插件体系）、忙时队列（latest-wins 去重）。
- **对 InsightaAI 的落地建议**见文末清单，优先级最高的是安全切割点逻辑、shared_prefix 压缩请求、工具输出熔断三个低成本项。

---

## 1. 论文核心：三层效率模型

论文把 harness 效率定义为"**非劣性质量门约束下，每单位稀缺资源产出的已验收工作**"，稀缺资源分三层：

| 层 | 稀缺资源 | 主要机制 |
|---|---|---|
| Token 效率 | 机器 token | Tool Search / PTC / 前缀缓存友好设计 / compaction+检索 / 感知瘦身 |
| 注意力效率 | 人类注意力 | Coordinator-Worker 架构、模型配对、异步压缩 |
| 杠杆效率 | 可复用能力 | Skills / Plugins / Mini Apps，复用盈亏平衡分析 |

关键实验数据：

- 同一 M4 checkpoint 塞进 8 个主流 harness：前六名分数 56.87%~58.18%（差 1.31pt），token 成本 20.68M vs 48.23M（**2.3 倍**）。
- 引用 Becker et al. 2025 随机对照试验：2025 年早期 AI 工具让有经验的开源维护者完成任务时间**增加 19%**，而参与者自以为变快了——"注意力税"的实证。
- Coordinator-Worker 模型配对：协调模型只占 ~10% token 且永不接触原始工具输出，执行路由给便宜模型（~90%），价格加权成本降 **55%~77%**。
- 交付结果：与 Claude Code 质量持平、token 少 57%，Pareto 前沿。

**给我们启示**：模型能力到顶后，竞争主战场在效率层。且"烧 token"是能力探索期的过渡形态，会被效率工程收割（参见与 Freehand 的对照，§5）。

## 2. 上下文管理源码解读

代码分两套独立系统 + 一个熔断层，三层互不耦合：

### 2.1 历史压缩（`packages/agent-modules/context-manager` + `packages/harness/src/agent-host/compaction`）

**触发时机**（`context-manager/src/settings.ts`）：

```
触发线 = contextWindow − max(reserveTokens(16k), 单轮maxTokens + 安全边际(2k))
```

- MiniMax-M3 的 512K/1M 大窗口固定用 90% 线；普通模型按公式。
- 用户配置 `compactionTriggerAt` 只能下调不能上调（`provider-budget.ts`）。
- 默认参数：压缩后**保留最近 20k token 原文**（`keepRecentTokens`）、最少 4 条消息才压、窗口未知兜底 128k。

**安全切割点**（`manager.ts:386` `safeCutForIndex`）——源码里最讲究的部分：

- 切割点永远不落在 `toolResult` 上；落在则回溯到发起调用的 assistant 消息。
- 工具组（assistant toolCall + toolResult）必须整体保留或整体摘要，切开会被 API 拒绝。
- 找不到合法切点 → `no_safe_cut_point`，**整个压缩放弃**，本轮照常发送。
- 摘要生成失败/为空 → 同样放弃（`manager.ts:100-111`）。
- 哲学：**省 token 永远让位于历史完整性**。

**压缩请求形状**（`config/compaction-config.ts`）：

- 默认 `shared_prefix`：压缩（checkpoint）请求共享主请求前缀 → 压缩调用本身命中提示缓存，只有尾部差异全价。
- 专用压缩模型三模式：`off` / `cache_expired` / `always`。`cache_expired` 最精妙：缓存活着就让主模型顺手压（白嫖缓存），缓存过期才切便宜模型（此时切换零损失）。

### 2.2 工具声明披露（`packages/agent-tools/src/mcp-disclosure`）——论文 Tool Search 的实现

**数据**：162 个 MCP 工具内联 schema = 46.2k token/请求，占总输入 60%、加权成本 40%。延迟加载后：每 session 输入 1016k → 545k，成本 **-44%**，通过率反而略升（88.5→93.0）。

**机制**：

- 扩展工具超 27.5k token 或 64 个上限 → 整体 defer；两个网关工具替代：`tool_search`（BM25）+ `mcp_invoke`（照走宿主验证和权限门）。
- **跨语言检索兜底**：中文查英文 schema 的 BM25 Recall@5 只有 0.111 → 每请求带 ~1.3k token 的服务器分组目录（catalog），首次有效工具调用提前 39%。`tokenize.ts` 的分词：camelCase 自动拆词 + 汉字单字/相邻二字（bigram）双份入索引。
- 检索结果自身也有熔断：单个返回上限 32KB，超限报 `oversized`（`bounded-tool-search.ts:23`）。

**Compaction 窗口冻结**（`window.ts:13-33`）——窗口 = session 开始或上次压缩之后：

- 窗口第一个 Turn 冻结工具声明 + catalog 字节，之后每个 Turn 声明完全一致 → 缓存持续命中。
- 变化分级处理（append-only 通知进 user message）：

| 变化 | 处理 | 是否 break 缓存 |
|---|---|---|
| 新增工具 | 转为 deferred | 否 |
| 移除工具 | 声明保留原位，调用报"会话内不可用" | 否 |
| deferred 工具定义变了 | catalog 行保留，提示先加载新定义 | 否 |
| inline 工具定义变了 | **结束窗口**（接受一次 cache miss） | 是 |

- 只有最后一种值得破缓存，因为"旧声明 + 新 schema 执行"会让模型为不存在的参数构造实参——正确性问题优先于省钱。
- 实测：54 对配对 session，变更后字节一致前缀 0% → 100%，未缓存输入 **-95.9%**。

### 2.3 工具输出熔断（三层闸门）

- **进历史前**：单结果 64KiB、MCP 原始细节 32KiB（`config/tool-result-compaction-config.ts`）——超限替换为 **2KiB 预览**（`harness/src/engine/kernel/default-extensions.ts`），非硬截断。
- **检索结果**：tool_search 返回上限 32KB。
- **截图**：Computer Use 截图上下文中最多保留 5 张（`cuMaxScreenshotsInContext`）。

### 2.4 Compaction 必须配检索

压缩阈值调低 + 按需检索：主请求成本 -28%、分数不动；关掉检索分数从 0.66 崩到 0.47。**压缩省的钱是用检索买回来的**。

## 3. 多智能体协同源码解读

### 3.1 架构：Hub-and-Spoke，深度锁死

没有控制权转移式 handoff，而是常驻中枢（主对话 agent 叫 Bunny，"AI Chief"）。任务定义（prompt 快照 `local-runtime-v2/prompt-snapshots/bunny-main-conversation.md:124`）：

> 任务是派发出的会话，跟用户创建的会话一样完整——能读写文件、上网、用 sub-Agent，**但不能继续派发 Bunny 任务**（深度 = 1）。

配套权限红线：主对话不许读应用源码/包/数据库，需要时"派个任务去调查"。

### 3.2 触发源协议——每种事件一套行为规范

| 触发源 | 行为规范 |
|---|---|
| `task_report` | 自动回报，禁止轮询/催报告。区分"派发的 run 回报"（验证后转述）与"用户在任务会话里自己发起的一轮"（默认不打扰，只在跨任务冲突时发消息） |
| `cron` | `[System CronTask]` 前缀注入，**明确降权为"系统事件、非用户新授权"** |
| `self_reminder` | 只做当初约定的单次检查，不再续订（防自我滋生提醒链） |
| `background notification` | 后台通知，同样非授权 |

`send_to_user` 有严格抑制规则：没有新结论就不发——治理"每步都汇报"的注意力税。

### 3.3 会话间消息注入：两层

1. **cron 会话路由**（`agent-modules/cron/src/types.ts:25`）：`root`（根会话）/ `sessionId`（**投递到指定会话**）/ `new`（每次新开 + `keepSessions`）。
2. **BusyQueue 忙时排队**（`busy-queue.ts`）：目标会话忙时不打断，空闲再注入。细节：
   - **Latest-wins 去重**：同一 cron × 同一会话只保留最后一条排队消息（防消息洪泛）。
   - **30 分钟 TTL**：drain 时丢弃过期项。
   - **删除清理**：删 cron 任务时连已入队的 tick 一起取消，防"幽灵投递"。
   - prompt 里还有"把工作**发回原任务**"的路径——后续需求追加到原会话，不丢上下文。

### 3.4 Cron 触发体系（`agent-modules/cron`，registry 22KB + executor 28KB）

- 任务用 **`.md` frontmatter 声明式定义**（prompt 在 markdown body）；`cron`/`once` 两种调度、时区、`deleteAfterRun`。
- **activeHours**：只在活跃时段触发。
- **报告投递到 IM**：`delivery: { channel, chatId }`。
- 执行链：per-(agent, cron) 历史写锁、消息车道（`CRON_MESSAGE_LANE`，与用户消息分道）。
- **连记忆清理都是 cron 任务**（`MEMORY_CLEANUP_CRON_NAME`）——系统维护工作也走自己的触发机制。

### 3.5 IM 触发体系

- Channel 插件协议（`shared/src/channel-plugin.ts`），飞书官方 SDK（`@larksuiteoapi/node-sdk`）直接进依赖；Telegram/Slack/微信各有适配。
- **平台格式限制变成给模型的响应提示**（`channel-format-hints.ts`）："Feishu 不渲染完整 HTML 和高级表格"、"Telegram 用 MarkdownV2、单条 4096 字符"——模型在哪个 IM 说话，就按哪个平台的约束排版。
- 入站消息带 `InboundContext`（chat_id、thread_ts 对齐飞书/Slack 线程语义）。

### 3.6 IM 时代的权限授予协议

Computer Use 授权：IM 直聊必须显式 `@computer-use`，运行时验证发送者就是创建 bot 的人；**群聊、Remote Control、以及由定时任务/task 报告/后台通知触发的回合一律拒绝授予**。与 cron "非授权"原则闭环：系统事件永远不能给自己提权。

## 4. PTC：代码化工具调用

模型写一段沙箱 JS 在 `run_code` 里循环/并行调 `tools.*`、本地过滤，**只有最终结果进对话历史**。同一任务：93 个单步请求 → 14 个。设计约束：

- 每个 `tools.*` 调用仍走宿主的 schema 验证、hooks、权限审批。
- 返回结构化错误而非 throw——一个调用失败不连累兄弟结果。
- 切换 PTC 模式开新 compaction 窗口（一次 cache miss），之后批量调用避免几十次缓存重读。

## 5. 参照系：微软 Freehand（对照组）

[microsoft/FreeHand](https://github.com/microsoft/FreeHand)（AgentOpt 系列，2026-12 开源）走的是**极简路线**，与 MiniMax 的工程加法形成两条路线对照：

- 只给前沿模型三样东西：~200 词环境说明、一个 bash 工具、上下文自主管理权（自动压缩默认关）。
- 每轮给模型和人一块**计量表**（context/token/成本/耗时）——模型"看得见自己的钱包"是自主管理的前提。
- 实测：5 基准 × 3 模型族，平均得分最高（63.2%）、单任务成本最低（$3.41）。
- 明说：弱模型上传统 harness 依然更好。
- 取舍：无沙箱、无确认提示，边界自己用容器画。

**结论**：两条路线不是对手，是能力前沿与效率前沿的一前一后；分界线是模型能力——模型越强，harness 该越薄。

## 6. 附：GPT-6.3 Astra 游戏生成的原理（旁证）

OpenAI 2026-12-11 旗舰模型（`gpt-6.3-astra`）"一句话出 3D 游戏"的机制：代码即资产（Three.js/GLSL/Blender Python 程序化生成）、驱动真实引擎（Computer Use 操作 Godot / Codex 写场景）、持久模式（单构建最长自主迭代 24h，费用约 3 倍）、**原生运动+音频感知**（审查自己渲染的多帧视频修手感——verifier 变强的标志）。

冷水：Artificial Analysis 幻觉率不降反升 5pt 至 64%；编程代理榜第 5。对一次性娱乐产出烧 token 是合理定价，生产工作流才该讲究效率。

## 7. 对 InsightaAI 的落地借鉴清单

按"省钱效力 ÷ 实现成本"排序：

### 第一梯队（改动小、收益大）

1. **工具输出熔断**：单结果 64KiB → 2KiB 预览替换。一个 if 语句的功夫，直接砍二次方历史增长的主犯。
2. **shared_prefix 压缩请求**：compaction 请求共享主请求前缀，白嫖提示缓存。配合 `cache_expired` 模式逻辑。
3. **MCP 工具裁剪/延迟披露**：审计当前会话挂载的 MCP server，按项目场景裁剪；长期做法是 27.5k/64 工具上限 + BM25 检索 + 服务器分组目录兜底（注意中文 bigram 分词的跨语言适配）。

### 第二梯队（需要一点工程）

4. **安全切割点逻辑**：toolResult 与 assistant 绑定、工具组整体处理、无切点则放弃压缩——防 API 拒绝的完整性保障。
5. **compaction 必须配按需检索**：只压不检等于扔记忆（分数 0.66 → 0.47 的教训）。
6. **窗口冻结分级策略**：append-only 通知 + 四级变化处理表（见 §2.2）。
7. **触发线公式**：`窗口 − max(预留, 单轮输出+边际)`，大窗口用百分比线；压缩后保留最近 20k 原文。

### 第三梯队（协同层，视需求）

8. **触发源协议**：把"cron 不是授权"这类安全语义写成行为规范（尤其配合 IM/定时触发时）。
9. **BusyQueue latest-wins + TTL**：几十行代码，防消息洪泛。
10. **cron 会话路由三模式 + activeHours**：agent 自维护任务（如记忆清理）也走 cron 的设计。

### 明确不抄的

- 深度锁死的 hub-and-spoke 中"主对话不许读源码"红线——适合产品级 Chief agent，与我们当前的开发助手定位不同，按需取舍。
- IM channel 插件体系——工程量大，等有真实 IM 接入需求再启动。
