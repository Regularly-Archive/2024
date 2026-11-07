# Percho Subagent 实现分析

> 状态：研究整理
> 日期：2026-11-07
> 上游：[Jaxton07/percho](https://github.com/Jaxton07/percho)（main，分析时版本）
> 关联：[percho-fork-design.md](../architecture/percho-fork-design.md) §4（subagent → Insighta DelegateTool 替换决策）、[percho-kernel-swap-design.md](../architecture/percho-kernel-swap-design.md)
> 源码：核心文件已抓取至 `%TEMP%\percho-src\files\` 备查（raw.githubusercontent 不可达，经 GitHub contents API base64 解码获取）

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
