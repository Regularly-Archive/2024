# Percho Subagent 实现分析

> 状态：研究整理（2026-11-07 首版：上游 main 分析；2026-11-09 增补：版本差异 / Pi 内核与 pi-subagents 生态 / todo 面板 / Insighta 接线现状 / 权限体系 / Codex 与 DeepSeek Harness 横向对比）
> 日期：2026-11-07（2026-11-09 增补 §10-§15）
> 上游：[Jaxton07/percho](https://github.com/Jaxton07/percho)（main，§1-9 基于分析时版本）
> 本地：InsightaAI.Agent.Desktop（fork 基线 f523119 / 2026-10-08，工作分支 feature/context-usage-event，§10/§12/§13/§14 基于该基线）
> 横向参考：[openai/codex](https://github.com/openai/codex)（Rust CLI）、[deepseek-ai/deepseek-harness](https://github.com/deepseek-ai/deepseek-harness)（插件化内核 cordis，§15）
> 关联：[percho-fork-design.md](../architecture/percho-fork-design.md) §4（subagent → Insighta DelegateTool 替换决策）、[percho-kernel-swap-design.md](../architecture/percho-kernel-swap-design.md)
> 源码：核心文件已抓取至 `%TEMP%\percho-src\files\` 备查（raw.githubusercontent 不可达，经 GitHub contents API base64 解码获取；npm 包内容可经 registry.npmjs.org readme/tarball 获取）

## 1. 总体模式

Percho 的 subagent 是**单工具 + 进程内隔离子会话**：

- 没有独立 subagent 进程。内置一个 `subagent` 工具，每个子代理通过 Pi SDK 的
  `createAgentSession` 在同一 Node 进程内创建一个完全隔离的子会话。
- 深度固定为 1：子会话工具白名单在构造时剥掉 `subagent`/`subagent_*`（runner.ts:241），
  物理上不可能二次派生。
- 与第三方 subagent 扩展互斥（mutex.ts）：内置工具后写覆盖同名扩展工具，
  `subagent_*` 家族配套工具（wait/status 等）显式停用。
  `isSubagentToolName()`（shared/subagent.ts）是家族判定的单一来源。

### 文件地图

| 文件 | 行数 | 职责 |
|---|---|---|
| `packages/shared/src/subagent.ts` | 183 | 运行数据契约 + 从工具结果 details 提取 runs（结构检测，不依赖工具名） |
| `packages/backend/src/tools/subagent/tool.ts` | 268 | 工具定义：参数 schema、single/parallel 编排、槽位与 partial result |
| `packages/backend/src/tools/subagent/agents.ts` | 181 | markdown+frontmatter 定义解析、builtin/user/project 三层发现 |
| `packages/backend/src/tools/subagent/runner.ts` | 407 | 核心：隔离子会话创建、模型/thinking 解析、事件转发、终结与清理 |
| `packages/backend/src/tools/subagent/policy.ts` | 86 | 边界执行：git 白名单、Percho 状态保护、deny patterns |
| `packages/backend/src/tools/subagent/prompt.ts` | 34 | SUBAGENT_CORE / describeBoundaries / REPORT_GUIDE 三件套 |
| `packages/backend/src/tools/subagent/summary.ts` | 43 | 从子会话 branch 派生机器事实（改动文件/命令/时长） |
| `packages/backend/src/tools/subagent/mutex.ts` | 46 | 内置与第三方 subagent 工具互斥 |
| `packages/desktop/.../SubagentRunCard.tsx` | 67 | run card：每个子代理一行，点击开只读检视页 |
| `packages/desktop/.../subagent-return.ts` | 60 | child→parent 返回关系的 zustand 叶子 store |
| `packages/desktop/src/main/task-notifications.ts` | 103 | 后台子代理完成 → 系统通知 → 点击导航 |

测试覆盖 12 个文件（subagent-runner/mutex/policy/prompt/agents/shadowing/stop/run-facts/
event-gate/runner-thinking/runs/tool），另有 `scripts/smoke-subagent.mts` 冒烟脚本。

## 2. 工具编排（tool.ts）

**参数**：`{agent?, task}` 单跑；`{tasks: [...]}` 并行（上限 8 任务、并发 4、单结果 50K 截断）。
互斥约束不做在 schema，运行时兜底校验。

**Schema 拍平经验**（tool.ts:24-29，直接适用于 DelegateTool）：
刻意不用 `Type.Union/Intersect`，拍平为单一 object schema——
- openai-completions 路径原样发送 schema，anyOf 顶层无 `type:"object"` → DeepSeek 直接 400；
- anthropic 路径 `convertTools` 只保留顶层 properties/required，anyOf 被剥成空 object →
  模型失去参数描述（kimi 断流/参数空洞的诱因）。

**固定槽位**：结果按请求顺序归位（完成顺序不定，模型看到的顺序与请求一致），
通过 `onUpdate` 持续发 partial result：`queued → running → done`，前端拿到流式进度。

**失败语义**（finalizeSubagentResult）：
- single：任一失败 = isError；
- parallel：只有全部失败才 isError；部分失败在 content 里给 Error 行让模型自行消化；
- 用户中止（aborted）不算任务失败，content 里明确标注双语说明。

**返回给模型的**：子代理最终报告 + 机器派生事实（changedFiles 前 15 条、duration、tokens）。
**完整 transcript 不返回**——用户从 run card 点开子会话检视。Runs 是一次性的：
要继续工作就带着新信息重新派发。

**项目级 agent 需确认**：`confirmProjectAgents !== false` 且任务引用了 project 来源的
agent 定义时，经 `ctx.ui.confirm` 请求用户批准（projectTrusted 只影响能否被发现，
发现后引用仍要确认一次）。

**annotations**：`readOnlyHint: false, destructiveHint: true`。

## 3. Agent 定义与发现（agents.ts）

- 定义 = markdown + YAML frontmatter（`name/description/tools/model/permissionMode/deny/thinking`），
  注释明确说兼容"官方/community subagent 约定"（Claude Code 风格 agent 文件）。
- 三层发现，同名后者覆盖：builtin `worker` → user `~/.percho/agent/agents` →
  trusted project `.pi/agents`。项目不受信任则**完全不读** project 目录。
- builtin worker：`tools: ["read","write","edit","bash","grep","find","ls","webfetch"]`。
- 非法值不阻断加载：非法 deny pattern 收进 `denyWarnings`；非法 thinking 丢弃档位、
  留原文 `thinkingWarning` 给设置页提示。
- deny 数组解析：先文本正则截取 `deny:` 块（含缩进续行），再用 SDK 的 parseFrontmatter
  解析、逐条 `isDenyPattern` 校验（格式：`tool` 或 `tool: 通配文本`，通配只支持 `*`/`?`）。

## 4. 运行器（runner.ts，核心）

**子会话落盘隔离**：统一在 `{agentDir}/sessions-subagents/{项目slug}/`，与主历史物理隔离；
`isSubagentSessionPath()` 规范化后做前缀判定（防 `..` 绕过），打开时据此判定只读检视。

**三级优先级**（模型与 thinking 各一套，结构相同）：
设置页 per-agent 覆盖 > agent frontmatter > 父会话继承。
thinking 的 `undefined` 语义 = 不传显式档位，交 SDK 默认链（既有会话 > per-model > 全局默认）
并按模型能力 clamp；设置页脏值跳过回退 frontmatter。

**隔离手段**：
- `noExtensions / noSkills / noPromptTemplates`：用户扩展、技能、模板一律不加载；
- 角色指令经 `appendSystemPromptOverride` 注入：`[agent.systemPrompt, SUBAGENT_CORE,
  describeBoundaries(policy), REPORT_GUIDE, ...base]`（保留 SDK 基础指令与 APPEND_SYSTEM.md 发现）；
- `bindExtensions({ uiContext: makeUiContext({}), mode: "rpc" })`：UI 上下文纯 no-op，
  权限对话框永不触发，权限走 childGateConfirm 直通道。

**权限继承**：子会话权限请求走**父会话同一个 PermissionGate**（`gate.confirm`，
标题带 `[agent #n]` 前缀，绑定子会话自己的 cancellation signal——父中止时挂起的请求一并取消）。
mode 语义（policy.ts:37-39）：`subagentPermissionMode(parent, declared)` =
父是 default 则子也 default；父是 fullAccess 时子取 frontmatter 声明（缺省 fullAccess）。
**子不能超过父，只能收紧**。

**事件转发**：订阅子会话全部事件 → `traces.record` + `onEvent(sessionId, event, abort)`
转发给宿主（desktop 靠此实时流式渲染子会话内容）。token 用量从 `message_end` 累加；
`totalTokens` 是单条消息的累计上下文量，**取峰值不求和**（求和会重复计数）。

**终结判定**：等 `agent_settled` 而非 `agent_end`（runner.ts:321-322）——SDK 运行主体的
finally 保证正常结束/异常逃逸/abort 都会 settled；agent_end 在 overflow 重试（willRetry）
或异常时不算终结。

**abort 链路**：父 signal → cancellation.abort + session.abort → handle.completion
（等待 runner 全部清理完成，不能只等 SDK abort）。清理嵌套 finally 保证
unsubscribe → summarize → traces.stop → dispose → unregister → complete 全部执行。

**其他细节**：
- 任务文本以 `/` 开头也不触发命令解析：`prompt(task, { expandPromptTemplates: false })`；
- 子会话没有主会话的自动命名器，创建后立即 `setSessionName(agent + 任务首行前 30 字)`；
- LLM 错误不一定 throw：`stopReason: "error"` 体现在最后一条 assistant 消息上，要显式检查；
- sessionFile 创建即分配但首条消息才落盘：失败场景用 `existsSync` 判断，查不到就清空
  artifactPaths，不给卡片一个打不开的点击目标。

## 5. 边界执行（policy.ts）——"system-enforced, not suggestions"

即使 fullAccess 或 permissions.json 被禁用，以下边界依然生效（只能收紧，不能放开）：

1. **git 只读白名单**：status/diff/log/show/blame/rev-parse/ls-files/shortlog/grep。
   解析防绕过：env 赋值前缀剥离、shell 段拆分、命令替换、`-c/-C/--git-dir/--work-tree`
   全局选项直接拒绝（forbiddenGitCommand）。
2. **Percho 自身状态只读**（agentDir + permissions.json/auth.json/model-prefs.json/
   workspaces.json）：
   - bash：文本匹配（注释坦承"刻意只做文本匹配，不是沙箱"）；
   - edit/write：规范化路径前缀判定，处理 `@` 前缀、`~` 展开、`file://` URL、Unicode 空格。
3. **deny patterns**：`tool` 或 `tool: 通配文本`，经 patternMatchesToolCall 匹配。

系统提示同步告知模型边界及"被拒绝后不要换措辞重试，报告阻塞"。

## 6. 提示词三件套（prompt.ts）

- **SUBAGENT_CORE**：一次性任务、父只看最终报告、不能中途提问（歧义自行取合理假设并声明）、
  自己验证到项目自身的检查通过（不许报未验证的成功）、并发编辑冲突自行重读重做、
  不许派生子代理/提交/切分支/碰宿主配置。
- **describeBoundaries**：把强制边界逐条写进系统提示。
- **REPORT_GUIDE**：四段式报告（Status: done/partially/blocked；Changed: 文件+一行 why；
  Verified: 跑过的命令和结果；Left: 未竟事项和需父代理决策的事），15 行内，
  不贴代码日志，用任务同语言。

## 7. 机器事实派生（summary.ts）

从子会话 branch（`SessionManager.getBranch()`）派生 `SubagentRunSummary`：
changedFiles（+/- 行数按路径累加）、bash 命令列表（含 isError）、failedCommands、duration。
**派生失败回落空事实、不改变任务状态**（catch 后返回空 summary）。

## 8. Desktop UI 侧

**SubagentRunCard**（renderer）：
- 每个子代理一行："Worker N" + 状态点（运行中打字点 / 终态圆点），**不进工具折叠区**；
- 有 sessionFile 即可点击（运行中就能进），滑入过渡打开只读检视页；
- 状态映射 `subagentUiStatus`：failed → error，其余直通。

**subagent-return store**（renderer/stores）：
- child→parent 关系的独立 zustand 叶子 store（内存态不落盘）；
- 为什么不用普通 Map：关系在 `openFromHistory` **之后**才写入（那时已渲染过一轮），
  普通 Map 不触发 re-render；且叶子模块只 import zustand，避免 renderer 模块环；
- 生命周期：只有真正打开子会话且它是最新导航意图才写；父会话被 GC 卸载**不清**
  （靠 parentFile 重开）；会话被删除才清（作为父 forgetChildrenOf、作为子 forgetChild）；
- 同一子会话被不同父先后打开，最新入口覆盖。

**后台通知**（main/task-notifications.ts + observer）：
- 子代理完成 + 窗口后台（未聚焦/不可见/最小化）→ 系统原生通知；
- 点击 → restore/show/focus → 队列只存用户点击（不存任务结果），renderer ready 后投递导航；
- 目标有效性校验（sessionFile 仍存在）通过才导航；
- 整条链 try-catch 包裹："通知的 bug 不能打断 SDK 事件投递、不能把成功任务变成错误"。

## 9. 对 Insighta fork 的结论

**冲突点（必须直说）**：Percho runner 的每一层——`createAgentSession`、`SessionManager`、
`DefaultResourceLoader`、`bindExtensions`、`session.subscribe`——全部构建在 Pi SDK 的
进程内 API 上。按终局目标（完全移除 Pi），runner 主体无法直接保留，
需映射到 `insighta run --session` 子进程模式（每 turn 一进程 + JSONL 事件流）。

**可直接复用**：

| 层 | 内容 | 复用方式 |
|---|---|---|
| agents.ts | markdown+frontmatter 约定、三层发现、宽松解析 | 几乎零 Pi 依赖，移植到 DelegateTool 的定义加载 |
| tool.ts | 固定槽位、partial result、finalize 失败语义、schema 拍平 | DelegateTool 编排骨架照用 |
| shared 契约 | SubagentRunData/Summary、isSubagentToolName、extractSubagentRuns | 已在复用清单（fork-design §3，~95% 保留） |
| UI | SubagentRunCard + return store + BackButton | run card 只读检视 UX 保留（fork-design §4 已拍板） |
| policy/prompt | git 白名单、只能收紧、报告四段式思路 | 实现需对着 insighta 的权限通道（IpcPermissionHook）重写 |

**值得抄走的实现细节清单**：
1. schema 拍平避免 Union/Intersect（DeepSeek 400 / kimi 断流的兼容坑，对 DelegateTool 同样适用）；
2. 等 `settled` 型事件而非 `end` 型事件做终结判定（重试/异常场景 end 不可靠）；
3. totalTokens 取峰值不求和；
4. sessionFile 用 existsSync 验证后再给卡片 clickable；
5. 并发 4 / 任务 8 / 内容 50K 的默认上限组合；
6. "只能收紧"的权限继承语义 + 边界在系统提示中显式声明"被拒勿重试"；
7. 中止状态与失败状态严格区分（aborted 不是 failed，模型端明确告知）；
8. 通知链路"副作用失败不影响主事件流"的防御式包裹。

## 10. 本地 fork 快照与上游 main 的版本差异（2026-11-09）

本地仓库保留 upstream remote，`git log --all` 可见上游在 fork 基线后的持续演进
（#145/#148/#151 等 PR 均在 `upstream/main`，工作分支不含）。两个基线的 subagent 差异：

| 维度 | 本地 fork 基线（f523119，2026-10-08） | 上游 main（§1-9 分析版本） |
|---|---|---|
| backend 文件 | tool / runner / agents / mutex / index 共 5 个 | + policy.ts / prompt.ts / summary.ts |
| builtin agent | `scout`（只读侦察） | `worker`（读写 bash 全能） |
| frontmatter | name / description / tools / model / thinking | + permissionMode / deny（denyWarnings） |
| tool.ts | 243 行 | 268 行 |
| runner.ts | 320 行 | 407 行 |
| shared/subagent.ts | 147 行 | 183 行 |
| SubagentRunCard | 60 行（呼吸圆点） | 67 行（打字点） |
| renderer extras | — | subagent-return store、后台系统通知 |

**演进方向解读**：上游把 subagent 从"只读侦察"升级为"全能 worker + 系统强制边界 +
结构化报告 + 机器事实派生"（即 §5-§7）。对 Insighta DelegateTool 的启示：能力放开
（读写/bash）必须与边界执行（policy 白名单、只能收紧）、报告规范（REPORT_GUIDE）
捆绑推进，单独放开能力而不设边界是坑。

fork 后本地侧 subagent backend 仅动过一次（784d88c 拆 Insighta/pi thinking 常量），
其余演进全部停留在上游。

## 11. Pi 内核与 pi-subagents 生态现状（2026-11-09）

**Pi 内核**（[earendil-works/pi](https://github.com/earendil-works/pi)，120K+★，
v1.5.0 / 2026-11-02，monorepo：agent / ai / coding-agent / durable / chord / codemode /
mcp / tui 等包）：

- README 官方定位原话："Pi ships with powerful defaults but **skips features like
  sub-agents and plan mode**... install a package that does it your way."
  内核明确不内置 subagent，把它留给宿主/扩展生态——印证 fork 决策：Percho 的内置
  subagent 是桌面宿主自己的实现，Pi 本体演进不改变其性质。
- 内核提供的是**原语**：`createAgentSession` / `SessionManager` / `DefaultResourceLoader`
  / extensions / skills / RPC / TypeScript SDK——Percho runner 全部构建其上（§9 冲突点
  的另一面：.NET 侧无对位物，这正是 run 子进程接入形态的由来）。

**pi-subagents**（[nicobailon/pi-subagents](https://github.com/nicobailon/pi-subagents)，
社区扩展，npm 最新 0.87.0 / 87 个版本，要求 Pi ≥ 1.2.0）是事实上的标准 subagent 扩展：

- Foreground：父进程内子 session、会话内流式；Background：detached runner 进程持续
  工作可后查（`subagent_wait` 的 completions 即其返回形状，shared/subagent.ts 已兼容）；
- `subagents_enable` loader 模式：新会话先只暴露小 loader 工具，用户请求/指令授权委派
  后才激活完整 subagent schema——防止 mid-conversation 加工具使 provider 丢 prompt
  cache；"复杂度本身不构成委派授权"；
- 内置家族：scout / researcher / evidence-auditor / worker / reviewer / oracle / delegate；
- FleetView（TUI 常驻面板）+ `/subagents-fleet` inspector（浏览 / 读 transcript /
  steer / stop）；`/council` 多模型议事、`/parallel-review`、`/review-loop` 工作流；
- missions & schedules（持久任务记录 + 定时运行）、watchdog（对抗式变更审查 + LSP
  检查 + 子代理工具权限）、`maxSubagentSpawnsPerRun=64`（单次 run 树累计委派预算）；
- 观测性：lifecycle artifacts / events / logs / session sharing。

**对 Insighta 的参考点**：

1. loader 模式（延迟激活工具保 prompt cache）——Insighta 的动态 Skill 披露（Layer 4A
   先展示名称、激活才注入完整 Instructions）已同构，但"激活改变工具集 → 影响缓存"
   的成本意识值得在 CLI/desktop 侧显式化；
2. Percho shared 契约显式兼容 pi-subagents 返回形状（extractSubagentRuns 双路径）——
   Insighta 若做通用 run card，同样应按"结构检测"而非工具名判定；
3. `maxSubagentSpawnsPerRun` 的累计预算思路可对应 Insighta L3 编排的委派深度/预算
   控制（当前强制深度 1）。

## 12. todo / 任务面板（2026-11-09）

任务面板与 subagent 是**平行的两个独立机制，代码零耦合**（backend `tools/todo.ts` 与
`tools/subagent/` 互不引用），关系是概念层配合而非实现层依赖：

| | todo | subagent |
|---|---|---|
| 本质 | 主会话自己的任务清单（计划与进度） | 把某项工作外包给隔离子会话执行 |
| 状态来源 | 模型自报（调工具声明状态） | 系统观测（exitCode / error / agent_settled） |
| 数据协议 | 全量替换（≤50 项，单 in_progress） | 固定槽位归位（完成顺序不定） |
| UI | TodoPanel 悬浮胶囊（常驻右上角） | SubagentRunCard 独立行（不在工具折叠区） |
| 生命周期 | compaction 后重注入上下文 | 子会话 jsonl 落盘 + 只读检视页 |

todo 三件套：

- `tools/todo.ts`：内置 todo 工具（Claude Code TodoWrite 同款全量替换协议；模型可见
  content 即当前清单，故无 todo_read）；
- `tools/todo-reminder.ts`：inline 扩展，`session_compact` 置位后在下一次 LLM 调用前
  注入 display:false 的 CustomMessage——用 Pi 的 `context` 事件而非
  `before_agent_start`（overflow willRetry 同一 run 内重试时后者不再触发）；
- `TodoPanel.tsx`：消息区右上角胶囊，呼吸灯由 agentActive（agent_start → end/settled）
  驱动，点击展开完整列表；LAN 端同构。

典型配合工作流：todo 拆解清单（面板看全局进度）→ 适合并行的项调 subagent（run card
看每个子代理实时状态）→ 回填 todo 状态。todo 回答"整体做到哪了"，subagent 回答
"这一步谁在干、干完没有"。

**对 Insighta 的意义**：todo 是 PiBackend 特有能力，无 Insighta 对位（见 §13）。
若要接 TodoPanel，缺的不只是工具本体——Insighta 三级压缩是摘要式替代，没有
"compaction 后重注入"挂点，需要在压缩策略里保留 todo 状态（如摘要生成时强制保留）。

## 13. Insighta 内核模式接线现状（2026-11-09）

subagent UI 与任务面板的全部基础设施**只服务 PiBackend**；Insighta 会话下：

- `insighta/aware-backend.ts`：`getTodos` 对 Insighta 会话 stub 返回 `[]`
  （TodoPanel 空列表 return null，静默不渲染）；
- `insighta/bridge.ts` 头注明确：fork/recall、slash commands、quota、project trust、
  todos 为 PiBackend 特有能力，Insighta 无对位；
- Insighta `delegate` 工具结果**未映射** `SubagentRunData`——run card 数据源仍是
  Pi 子会话 jsonl 的 sessionFile，insighta/ 目录（event-mapper / bridge）无 delegate
  引用。

即：§9 复用清单中的 UI / 契约层物理就位但无数据流入。待办即 fork-design §4 拍板的
"DelegateTool 替换 + run card 只读检视 UX 保留"，落点为 delegate 工具结果（含
`ToolResultArtifactInfo` 子会话引用）→ `SubagentRunData` 的映射层，以及子会话只读
检视从"jsonl 路径"换成"子会话 artifact 引用"。

### 13.1 接入缺口实证：两件事，不是一个（2026-11-12 补）

主库 CLI + desktop 双侧代码核查（纯分析，未改动）确认 S1 实际要补**两个独立缺口**：

**缺口一：事件带宽——"看不到返回值"的真正根因。**
`AgentToolEndEvent` 只带 `ResultPreview` 一个字符串字段，且 `ToolCallExecutor`
硬截 100 字符（`ToolCallExecutor.cs:172`）。desktop `event-mapper.ts` 的
`onToolEnd()` 只能拿这 100 字符拼 `toolResult.content`，实时流里工具结果卡窄得
基本不可读。这不是 details/Metadata 缺失的直接后果——**回放链路是完整的**：
`session-messages.ts` 从 messages.jsonl 的 `tool` role 记录读 `tool_result` 块，
`attachResult()` 把完整 output 挂回 tool call，刷新/resume 后正文就能看到全量。
即：正文可见性问题与结构化通道问题正交，修 Metadata 不解决正文带宽，反之亦然。

**缺口二：结构化通道——details 的同构对应物缺失。**
pi 侧 `AgentToolResult` 的 `content`（给模型的文本，50K 截断）与 `details`
（给 UI 的结构化 `SubagentDetails`，不进模型上下文）是同一结果的两层视图；
`extractSubagentRuns()` 从 `details.results[]` 结构检测出运行组点亮 SubagentRunCard。
Insighta 的同构分层是「LLM 上下文投影（preview + artifact 脚注）」↔
`ToolResult.Metadata` + `AgentToolEndEvent`，但当前 `AgentToolEndEvent` 没有结构化
字段——desktop event-mapper 注释已自我承认："AgentToolEndEvent 只带
resultPreview 字符串，结构化返回值走不了 details 提取路径（pi 的
tool_execution_end 形态），故需要本专属事件"。

**S1 实施拆解（据此更新 TODO #34）：**

1. 事件带宽：加宽 `agentToolEnd` 的预览（或透传 artifact 预览策略）——先做，
   否则子代理卡片的正文部分依旧是 100 字符；
2. Metadata 组装：`CliInsightaSubagentAdapter` 填 `ToolResult.Metadata`
   （agent / model / tokens / childSessionId / artifactsDir）；
3. 事件透出：`AgentToolEndEvent` 增加结构化字段（或专属事件），desktop
   event-mapper 按 `extractSubagentRuns` 同构检测组装 details → SubagentRunCard；
4. 子会话检视：Insighta 走 childSessionId + 现成 session replay（见 S1 拍板）。

## 14. 权限体系：Pi 原语与 Percho 四层（2026-11-09）

### 14.1 Pi 内核：只有挂点，没有权限系统

Pi 本体无权限机制（"powerful defaults" 哲学的延续），仅提供两个原语供扩展实现：

- `pi.on("tool_call", handler)`：工具执行前钩子，handler 返回 `{block: true, reason}`
  即阻断，reason 回传给模型；
- `ctx.ui.confirm()`：阻塞式确认通道，扩展可弹问题等用户应答。

整个权限体系都是 Percho 桌面端用这两个原语实现的（`packages/backend/src/permissions/`
：gate / config / extension / pattern / audit / tmp-zone 六模块）。与 Insighta 把权限
做在宿主侧的思路同构。

### 14.2 Percho 内置权限扩展（主会话层）

`makePermissionGateExtension` 挂在 tool_call 钩子上，求值链有严格顺序：

```text
① 全局规则 deny   → block（任何后续层不可覆盖）
①' 系统临时区豁免  → os.tmpdir ∪ /tmp 的路径/rm 目标 → outside.temporary
                    （默认 allow，可升 ask，防 agent 临时工作流被打断）
②  路径边界（读写分离）→ projectRoot ∪ workspaces.json 多根；界外读放行、界外写确认
③  项目记忆放行    → workspaces.json allowed[]（allowDir/allowAlways 持久化），
                    可覆盖 ask 不可覆盖 deny
④  ask → confirm 弹窗 → 带 kind/suggestDir 元数据，ApprovalDock 出第四按钮「允许此目录」
```

默认规则哲学："**宽松 + 高危兜底**"（coding agent 效率优先）：默认 `*: allow`、bash
默认放行，仅对枚举高危命令 ask（sudo、rm 家族、mkfs/dd/shred、git push -f、
git reset --hard、`curl | sh` 等）。两个自保护设计：

- **权限系统自身防篡改**：任何触及 `permissions.json / workspaces.json / auth.json /
  trust.json` 的 bash 命令或 edit/write 一律确认（防模型改权限给自己放行）；
- **enabled 开关无 UI 入口**（只能手改配置文件，注释标注 "spec D7 隐藏逃生舱"）。

会话内 `alwaysAllowed`（按 title 键）为内存态，跨会话授权由 PiBackend 落
`workspaces.json`；全程有审计日志（PermissionAuditLog）。局限作者在注释中坦承：
bash 无法用路径模式约束（cd 任意跳）、符号链接逃逸不在范围——**文本匹配不是沙箱**。

### 14.3 subagent 层：声明收紧 + 边界强制 + 单向继承

**① frontmatter 声明**：agent 定义可带 `tools` 白名单、`deny` patterns（`tool` 或
`tool: 通配文本`）、`permissionMode`。runner 组装子会话时先过滤 `subagent` 家族工具
（深度 1 硬编码）。

**② 边界执行**（policy.ts，"system-enforced, not suggestions"）：子代理版权限扩展
多带 `subagentPolicy` 参数，tool_call 时**先跑边界检查再走常规求值链**：

- deny patterns 命中 → block；
- **git 只读白名单**：子代理只许 `status/diff/log/show/blame/rev-parse/ls-files/
  shortlog/grep`；防绕过：env 赋值前缀剥离、shell 段拆分、命令替换展开、
  `-c/-C/--git-dir/--work-tree` 全局选项直接拒绝；
- **Percho 自身状态只读**：agentDir 及四个状态文件，bash 文本匹配 + edit/write
  路径规范化判定（处理 `@` 前缀、`~` 展开、`file://`、Unicode 空格）。

关键承诺：**即使 fullAccess 这层也生效，只能收紧不能放开**。系统提示同步注入
`describeBoundaries(policy)` 并告知模型"被拒绝勿换措辞重试，报告阻塞"。

**③ 权限模式继承（单向收窄）**：

```typescript
subagentPermissionMode(parent, declared) =
  parent === "default" ? "default" : (declared ?? "fullAccess")
```

父会话是 default → 子**强制** default（frontmatter 声明 fullAccess 无效）；父是
fullAccess → 子可用声明值，缺省 fullAccess。**子代理的权限上限 = 父会话的权限**。

**④ 确认冒泡**：子代理的 ask 转发到**父会话同一个 PermissionGate**，标题加
`[agentName #N]` 前缀；`alwaysAllowed` 按完整标题键——授权粒度天然是
per-agent + per-title 的，子代理的"总是允许"不会污染父会话同名操作。

### 14.4 第四层：fullAccess 逃生舱

会话级 `PermissionMode`（内存态，每次 tool_call 实时读，切换即时生效）。fullAccess
下求值链**照跑但全部降级**：deny/ask 一律"写审计 + 放行"（含自保护规则——用户明示
接受的语义）。审计是唯一的事后追责线。

### 14.5 与 Insighta 的对照

| 机制 | Percho | Insighta 现状 |
|---|---|---|
| deny 边界（不可绕过） | policy.ts 边界 + 规则 deny | ✅ SecurityPolicyHook（语义相同） |
| 子代理工具白名单 | frontmatter tools + 深度 1 | ✅ ExcludedToolNames + 深度 1 |
| 确认通道 | uiContext.confirm → ApprovalDock | ✅ IpcPermissionHook / ToolPermissionHook |
| 会话内授权持久化 | gate 内存 + workspaces.json | ✅ SessionToolPermissionStore |
| 子代理权限模式 | **继承父会话**，可声明、单向收窄 | **静态预授权**：不挂交互 hook，SecurityPolicyHook 只 deny |
| per-agent deny / git 白名单 / 审计 | 有 | deny_list 仅全局级且仅 bash；无命令级白名单、无审计 |

哲学差异：Percho 是"**子代理权限 = 父权限的投影**"（确认冒泡到父 UI，细粒度但
有人值守前提）；Insighta 是"**子代理静态预授权 + deny 兜底**"（无人值守友好，桌面
后台场景更顺，但粒度粗——要么预授权要么拒绝）。借鉴优先级：per-agent deny patterns
（SubagentDefinition 加声明字段映射进子 Agent DenyRules，改动小）> 命令级只读白名单
> 审计日志。

生态注脚：pi-subagents 的 watchdog 是另一条信任路线——不拦执行而是**事后对抗审查**
（变更审查 + LSP 检查 + 子代理工具权限）；"事前拦截"与"事后审查"并行。

## 15. 横向对比：Codex 与 DeepSeek Harness（2026-11-09）

### 15.1 三家定位

| | Percho | Codex | DeepSeek Harness (DSH) |
|---|---|---|---|
| 形态 | Pi 宿主 + 内置 subagent 工具 | Rust CLI，**OS 级沙箱**为权限主体 | "Everything is a Plugin"，内核 cordis + 声明式子系统 |
| 子代理 | 桌面内置工具，进程内子会话 | agent-roles（TOML 角色文件）+ message-board 协作 + collaboration-mode 模板（**在建**，CHANGELOG 尚无 subagent 条目） | activation API + **subagent 树** + 收件箱等待 + Team 工具 |
| 权限主体 | 扩展钩子规则匹配（文本层） | 沙箱执行层（seatbelt / landlock / windows-sandbox-rs 家族 crate 齐全） | approval 事件瀑布 + sandbox 双 knob |
| 任务面板 | todo 工具 + TodoPanel 胶囊 | plan tool + cloud-tasks + worktree 隔离 | `todo/write` 快照事件 + plan 子系统 |

### 15.2 Codex 要点

- **权限 = 沙箱（强制）+ 审批（策略）双 knob**（`--full-auto`、`--yolo` 是预设组合）。
  约束在**操作系统层**（macOS Seatbelt / Linux Landlock / 自研 windows-sandbox-rs），
  不依赖模型自觉或文本匹配——与 Percho 最大分野（Percho 坦承 bash 匹配不是沙箱）。
- **多代理是新方向**：crates 有 agent-roles / agent-identity / agent-graph-store /
  runtime-agent-instance / message-board(-mcp/-client/-host) / collaboration-mode-
  templates。agent 定义是 **TOML 角色文件**（description 用于 spawn 工具指引、角色
  专属 config layer、spawn 昵称）；agent 间通过**消息板**协作而非函数调用返回值；
  worktree crate 提供 git worktree 并发隔离。
- 成熟度低于另外两家——多代理板块在快速建设中。

### 15.3 DeepSeek Harness 要点

**approval 子系统**（三家中最严谨）：

- **fail-closed 四态闭合枚举**：`allowed-once / rejected / cancelled / unavailable`
  ——应答者缺失、不负责、抛异常、不合规一律 `unavailable`，调用方对后三态全部拒绝。
  "不回答 ≠ 同意"由类型系统保证，不是约定；
- **审批请求有意不带工具参数**：应答者通过 `callId` 关联到已流式输出的调用界面，
  不渲染会漂移的参数副本（UI 与授权共享同一事实源）；
- **agent 路由**：审批请求带 `agent` 字段，UI 应答者只回答自己拥有的 agent；
- **策略写入走会话日志事件**（`approval/policy`），回放时重建。

**子代理权限——与 Percho 相反的取舍**：**委派子会话审批策略固定 `never`**——不让
子代理问人，约束靠沙箱 knob 而非审批流。配套：**`agentPreset` 独立于父组合选择，
且声明"不继承父上下文"**——子代理信任边界是显式声明，不是继承。

**permission-presets**：把 sandbox mode + approval policy 捆绑成具名预设
（`workspace-write`+`ask` / `danger-full-access`+`never`；`custom`/`auto` 保留名），
配置错误在**插件加载时即失败**。

**subagent 树**：祖先关系、运行归属、`maxDepth` 显式指定（超限 start 即拒）、
`delivery: parent|caller`（parent 注入父模型流 / caller 只回结果不污染上下文）、
历史子会话 descriptor 丢失时以 `mode: 'unknown'` 保持可发现但**不授予继续执行**。

**todo**：`TodoItem` 故意极简——`content` + 三态 status，**无 id/priority/activeForm**
（整表替换 last-write-wins 不需要稳定身份）；`todo/write` 事件仅写日志，回放投影
重建面板。

### 15.4 对 Insighta 的借鉴清单

1. **fail-closed 枚举化**（DSH）：IPC 权限超时 fail-closed 已做，但 `unavailable` /
   `cancelled` 语义区分值得显式化——超时、断连、宿主崩溃是三种可区分的拒绝原因，
   Telemetry 也好归因；
2. **审批请求用 callId 关联而非参数副本**（DSH）：desktop 权限预览（diff preview）
   已在做同构的事，确认方向正确；
3. **`delivery: parent|caller`**（DSH）：delegate 结果目前只能回父（PreferPersistence
   artifact）；未来 L3 编排里"只回 caller 不污染父上下文"是现成语义切分；
4. **权限预设捆绑**（DSH/Codex 同构）：thinking 档位 / profile / deny_list 是分散
   knob，桌面设置页迟早需要"权限预设"聚合层；扩展 deny_list 时预留可捆绑性；
5. **OS 级沙箱**（Codex）：远期方向；bash 边界与 Percho 同属文本匹配层，真正沙箱
   （Job Object / AppContainer on Windows）是长期项，现在不动；
6. **不值得抄**：Codex 的 message-board 协作（为图形多 agent 设计，与"深度 1 委派"
   定位不符）；DSH 的完整 activation 树（概念过重——连 DSH 都要 maxDepth 显式限深，
   Codex 多代理还没成熟，Insighta 强制深度 1 的决策被三方对比反向印证）。

一句话：**Percho 教"子代理权限是父权限的投影"，DSH 教"子代理权限是显式声明 +
fail-closed"，Codex 教"约束下沉到 OS 层"——Insighta 现状（静态预授权 +
SecurityPolicyHook + IpcPermissionHook fail-closed）离 DSH 哲学最近，补齐方向是
显式 per-agent deny 声明和拒绝原因枚举化。**
