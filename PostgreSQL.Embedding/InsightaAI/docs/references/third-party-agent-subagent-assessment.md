# 第三方 Agent 作为 Insighta 子代理的集成评估

> 状态：实证评估（2026-11-18，本机实弹；pi 为已上线基准，codex / dsh 为新增候选）
> 日期：2026-11-18
> 评估对象：pi（`@earendil-works/pi-coding-agent`，已集成）、OpenAI Codex CLI **0.154.0**、DeepSeek Harness dsh **0.2.2-rc.1**
> 关联：[agent-invocation-design.md](../architecture/agent-invocation-design.md)（子代理核心架构）、[percho-subagent-analysis.md](percho-subagent-analysis.md) §15（Codex/DSH 架构哲学对照）、TODO #20（ExternalCliAgentAdapter 设计草案）、TODO #37（pi 外部子代理，已上线）、AGENTS.md「Default IPC run 子进程 stdin 契约」

## 0. 结论（TL;DR）

**可行，且三家共享同一套集成基础设施。** Insighta 已有的「单 `delegate` 入口按 AdapterKey 路由 + 独立子会话 + artifact 结果 + 深度限 1」架构（pi 已示范）可直接容纳 codex 与 dsh：三家均为「JSONL 事件流 + 持久会话 + one-shot/resume」同构形态，骨架一次建成，每家只写一个薄 adapter（差异仅三点：终态事件名、会话句柄与续接方式、静态授权表达）。

| | pi（基准） | codex exec | dsh headless |
|---|---|---|---|
| 集成状态 | ✅ 已上线（#37） | 🟢 契约全绿，环境就绪，随时可实施 | 🟡 契约清晰，验收依赖 DeepSeek API key |
| 建议顺序 | 保持主通道 | **第一优先** | 第二优先（key 恢复后补实弹） |

## 1. 背景与范围

Insighta 子代理体系已建成静态预授权 + 独立子会话 + artifact + 深度 1 的核心（`InsightaAI.Agents.Subagents`），并通过 `CliPiSubagentAdapter` 验证了外部引擎接入：spawn `pi --mode json`，事件流消费至 `agent_settled`，会话落盘父会话目录，结果经脱敏进入父上下文。

TODO #20 已预留 `ExternalCliAgentDefinition` 设计草案（command / args / sessionPolicy / workspace / timeoutSeconds / maxOutputBytes），并以 `codex exec --json` 为例。本评估对该草案做实证补齐，并首次覆盖 dsh headless。

**评估范围**：headless 宿主契约（能否被程序化驱动并回传结构化结果），不评估各家的交互 UI、插件生态深度。架构哲学层面的对比（子代理体系、权限、沙箱设计）见 percho-subagent-analysis.md §15，本报告不重复。

## 2. 宿主契约对照（实测）

| 维度 | pi（基准） | codex exec 0.154.0 | dsh headless 0.2.2-rc.1 |
|---|---|---|---|
| headless 入口 | `pi --mode json <task>` | `codex exec --json <task>` | `dsh --profile headless --json <task>`（`-` 可读 stdin） |
| 事件流格式 | JSONL | JSONL（stdout） | JSONL（stdout），诊断走 stderr |
| 起始事件 | — | `thread.started`（`thread_id`） | `session`（`sessionId` + `cwd`） |
| 过程事件 | 事件流 | `turn.started`、`item.completed`（`item.type`: `agent_message` / `error` / …）、`error`（传输层重连） | `status`（`phase`: `turn_start` / `step_start` / `step_end` / `turn_end`） |
| 终态事件 | `agent_settled` | `turn.completed`（**自带 usage**） | `final`（`reason.kind` + `text`） |
| usage 计量 | 事件内 | `turn.completed.usage`：input / cached_input / cache_write / output / reasoning_output 五口径 | 待成功路径实证（错误路径未见） |
| 会话句柄 | sessionFile（绝对路径） | `thread_id` | `sessionId` |
| 会话续接 | resume 参数 | `codex exec resume <thread_id> --json`（**子命令形态**） | `--session-id <id>`（flag 形态） |
| 静态授权表达 | descriptor 工具白名单（恒 Silent） | `-s read-only\|workspace-write\|danger-full-access`（OS 沙箱强制；exec 无人工审批通道） | `--permission-mode <preset>` + `--approval-policy never` |
| 会话目录注入 | `--session-dir` ✅（父会话 `pi_sessions/<invocationId>/`） | ❌ 固定 `~/.codex/sessions/YYYY/MM/DD/` | ❌ 按 cwd 编码分桶 `~/.dsh/sessions/<cwd编码>/session-<id>/` |
| 落盘格式 | JSONL（明文） | `rollout-<ts>-<thread_id>.jsonl`（历史版本有 `.jsonl.zst` 压缩变体） | `session.v4.jsonl.zstd`（zstd 压缩） |
| 任务传入 | argv | argv 或 stdin（piped stdin 附加为 `<stdin>` 块） | argv（多词 join）或 `-` stdin |
| workspace 控制 | cwd 继承 | `-C/--cd <dir>`、`--add-dir`、`--ephemeral`（不落盘）、worktree 隔离 | cwd 继承（会话分桶依赖它） |
| 模型配置 | pi 配置体系（`~/.pi/agent/models.json`） | `-m`、`-c key=value`、`-p` config profile 分层 | `--patch` overlay 覆盖插件配置（见 §4.2） |
| stderr | 诊断（需排空） | 诊断噪音（skill 加载警告等，需排空） | 诊断（需排空） |
| 失败语义 | 事件 + 退出码 | `item.type=error` + 重连日志（WS×5 → HTTPS 降级）+ 退出码 | `final.reason.kind=error`（结构化错误码如 `MISSING_CREDENTIAL`）+ exit 1；**错误运行也落盘会话** |

## 3. pi：已上线基准

集成要点（详见 agent-invocation-design.md 与 AGENTS.md「pi 外部子代理」节）：

- `PiSubagentDefinition` + `CliPiSubagentAdapter`：spawn `pi --mode json`，事件流消费至 `agent_settled`；`SubagentDispatcher` 零改动（AdapterKey 路由当初已预留）。
- **spawn stdin 契约**（desktop-hang 根因修复）：`RedirectStandardInput=true` + Start 后立即 Close（EOF）、`RedirectStandardError=true` + 排空。此契约是 AGENTS.md 级约束，**任何新 spawn 点（含 codex/dsh adapter）一律遵守**。
- 会话注入父会话目录 `pi_sessions/<invocationId>/`，SessionReference 为可打开绝对路径；结果 PreferPersistence artifact + preview + 统一脱敏。
- pi 恒 Silent（外部引擎无钩子注入面）——codex/dsh 的静态授权形态与之天然同构（见 §5）。

## 4. 逐家实证

### 4.1 codex exec（0.154.0）——契约全绿

**成功路径事件流**（2026-11-18 实测，`codex exec --json --skip-git-repo-check -s read-only "Reply with exactly CODEX-OK…"`）：

```jsonl
{"type":"thread.started","thread_id":"01a1ed95-d778-70e3-8007-6e39a8d32be4"}
{"type":"turn.started"}
{"type":"item.completed","item":{"id":"item_0","type":"agent_message","text":"CODEX-OK"}}
{"type":"turn.completed","usage":{"input_tokens":18254,"cached_input_tokens":0,"cache_write_input_tokens":0,"output_tokens":6,"reasoning_output_tokens":0}}
```

**resume 实证**（`codex exec resume <thread_id> --json …`）：同 `thread_id` 延续；模型准确复述上一轮指令（"You asked me to reply with exactly: CODEX-OK"）；`cached_input_tokens=18240`（prompt cache 生效）。

**关键观察**：

1. **usage 随终态事件下发**，五口径齐全（含 cache 读写与 reasoning），可直接喂 Insighta 的子代理 usage 统计。
2. **resume 是子命令而非 flag**，且参数面与 exec 不同：`resume` 不接受 `-s`（沙箱继承原会话）。adapter 必须分叉两种入口的 flag 集。
3. **会话落盘可定位**：`~/.codex/sessions/2026/11/18/rollout-<ts>-<thread_id>.jsonl`（实测 99KB）。SessionReference 由 thread_id 扫描定位；无目录注入能力，与 pi 的「注入父会话目录」模式不同，需在结果里回传定位路径。
4. **stderr 有持续诊断噪音**（实测：加载 `~/.agents/skills/` 下 frontmatter 不兼容的 skill 警告）——排空契约必要，否则背压。
5. **skills 目录撞名**：codex 会扫 `~/.agents/skills/`（AGENTS.md 格式生态），与 Insighta 的 skills 目录是共享面；frontmatter 不合仅告警不阻塞。互操作文档应记一笔，避免用户困惑。
6. **传输层韧性**：默认 WebSocket 请求失败重试 5 次后降级 HTTPS（实测曾全超时——环境/网络依赖是运行风险，非契约缺陷）。`-m` / `-c` / `-p` 可换模型与 provider 配置，缓解端点依赖。
7. **授权语义**：exec 模式无人工审批通道，静态授权 = 沙箱档位选择。OS 级沙箱（read-only / workspace-write）比 Insighta 的工具白名单**更强制**，但粒度是目录级而非工具级（见 §6 边界）。

### 4.2 dsh headless（0.2.2-rc.1）——契约清晰，门槛在凭据

**事件流实证**（错误路径；成功路径待 key 恢复后补验）：

```jsonl
{"type":"session","sessionId":"session-4a5883f9-…","cwd":"D:\\Projects\\…\\InsightaAI"}
{"type":"status","phase":"turn_start",…}
{"type":"status","phase":"step_start",…}
{"type":"final","sessionId":"session-4a5883f9-…","reason":{"kind":"error","code":"MISSING_CREDENTIAL","route":"deepseek-official",…},"text":…}
```

**关键观察**：

1. **终态语义最干净**：`final` 事件携带结构化 `reason`（成功/失败同构）+ `text`，错误运行也产出 final + exit 1 + 落盘会话——终态判定 = final 事件 + 退出码双信号。
2. **静态授权有直接等价物**：`--approval-policy never` ≈ pi 的恒 Silent；`--permission-mode <preset>`（workspace-write 等）≈ descriptor 的能力声明。
3. **会话按 cwd 编码分桶**：`~/.dsh/sessions/--D-Projects-…-InsightaAI--/session-<uuid>/session.v4.jsonl.zstd`。集成时应把子进程 cwd 指到父会话专用目录（对齐 pi_sessions 模式），SessionReference 即可推导；zstd 压缩意味着回查需解压（dsh 自身 node 依赖里有 zstd 库可复用）。
4. **模型可换、provider 不可换**（实证边界）：headless 的 `agent-default-model` 插件由 dsh-headless patch 层注入（base 模板无此插件），默认 `deepseek-official/deepseek-flash`。**无 CLI flag 换模型，但 `--patch` overlay 可覆盖**——实测 patch 将 model 改为 `deepseek-chat` 后 `dump-config` 组合结果生效。provider 字段理论同样可 patch，但启动器只装了 DeepSeek 路由扩展，**非 DeepSeek 第三方路由（zhipu 等）无证据支持**。集成的运行门槛 = DeepSeek API key。
5. **与 pi 同源最深**：内置 `llm-pi-ai` 插件（spawn/fork provider）复用 pi 的 LLM 客户端生态，并打包 ACP SDK（`@agentclientprotocol/sdk`）。模型配置层可类比 pi 的既有经验。
6. **凭据现状**（本机）：`~/.dsh/.credentials.yaml` 中 `DEEPSEEK_API_KEY` 仅有 ref 无值（MISSING_CREDENTIAL）；历史会话（dc-api-library、dsh-explorer 项目）表明 key 曾配置过。恢复方式：dsh web 的 Models 页补值，或启动环境 export。
7. **usage 位置待实证**：错误路径未见 usage 事件；成功路径的计量载体（final 内或独立事件）是补验项。

### 4.3 共性契约要点（三家一致）

- **spawn stdin 契约**：`RedirectStandardInput=true` + 立即 Close、`RedirectStandardError=true` + 排空。dsh/codex 虽支持 stdin 传任务，集成仍用 argv 传任务以保持该契约（与 pi 一致；argv 长度上限同受 OS 约束）。
- **JSONL 逐行解析**：非 JSON 行容忍跳过（stderr 混入/诊断行），消费至终态事件 + 进程退出双确认。
- **超时兜底**：宿主策略（对齐 BashTool 120s 模式，子代理任务可更长），超时 Kill 进程树；dsh/codex 无每次调用级 timeout 参数，不暴露给模型。

## 5. 集成架构映射

### 5.1 ExternalCliAgentDefinition（TODO #20 草案的实证补齐）

| 草案字段 | pi | codex | dsh |
|---|---|---|---|
| command / args | `pi --mode json` | `codex exec --json`（resume 分叉） | `dsh --profile headless --json` |
| sessionPolicy | sessionFile 注入父目录 | thread_id + rollout 扫描定位 | sessionId + cwd 分桶（cwd 指专用目录） |
| workspace | cwd 继承 | `-C` 显式 / cwd 继承 | cwd 继承（兼会话分桶键） |
| 静态授权声明 | 工具白名单 | sandbox 档位（`-s`） | permission preset + approval never |
| timeoutSeconds / maxOutputBytes | 宿主策略 | 宿主策略 | 宿主策略 |

### 5.2 复用与新增

**骨架整体复用**（pi adapter 已建成）：spawn 契约、事件消费循环、PreferPersistence 结果 + 统一脱敏、`ToolProgressUpdate.Details` 实时状态（#34 S1 通道）、深度 1 结构性保证、子会话独立存储与父会话关联。

**每家 adapter 仅三点差异**：

| 差异点 | codex adapter | dsh adapter |
|---|---|---|
| 终态判定 | `turn.completed` + 退出码 | `final` + 退出码 |
| 会话句柄/续接 | thread_id；resume 子命令（flag 集分叉）；rollout 扫描定位 | sessionId；`--session-id` flag；cwd 分桶推导 |
| 静态授权映射 | definition 声明 → `-s` 档位 | definition 声明 → permission preset + approval never |

### 5.3 生命周期与结果处理（对齐既有设计）

- 发起：`delegate`（AdapterKey 路由）→ definition 查找 → adapter spawn（stdin 契约）→ `SubagentRunDetail` 快照上报（queued → running → session 回填 → done/failed）。
- 收束：终态事件 + 进程退出双确认；超时 Kill 进程树；结果统一脱敏 → artifact（PreferPersistence）+ preview 回父上下文；SessionReference 随结果回传（pi 文件路径 / codex rollout 路径 / dsh 会话目录路径）。
- 中断语义：外部引擎无 Insighta 钩子注入面，恒 Silent；宿主取消 = Kill 进程树（对齐 run 取消传播的待修项，外部子代理受益同一修复）。

## 6. 已知边界与风险

1. **deny list 不穿透外部进程**（TODO #20 已声明为边界而非缺陷）：Insighta 的 `SecurityPolicyHook` 管不到外部引擎内部的工具调用。缓解：codex 用 OS 沙箱档位（比白名单更强制，但目录级粒度）；dsh 用 permission preset；pi 用 descriptor 白名单（引擎侧执行）。外部子代理的能力声明是「宿主期望」而非「宿主强制」，文档与 UI 应如实呈现。
2. **凭据与端点依赖**：codex 依赖 OpenAI 端点可用性（实测 WS 超时×5 → HTTPS 降级，环境修复后正常）；dsh 锁定 DeepSeek 官方路由（provider 不可换，模型名可经 `--patch` 换）。两家的 key/网络是运行前提，adapter 应把凭据错误（如 dsh `MISSING_CREDENTIAL`）映射为清晰的子代理失败原因，而非裸 stderr。
3. **会话目录不可注入（codex/dsh）**：与 pi 的父会话目录注入模式不同，子会话散落在各自全局目录。影响：会话清理/归档需按句柄定位；desktop 回查链路要支持外部路径。dsh 可用 cwd 指桶缓解，codex 只能扫描定位。
4. **skills 目录共享面**：codex 扫 `~/.agents/skills/`，与 Insighta skills 撞名但 frontmatter 不兼容（仅告警）。不是缺陷，但跨引擎技能生态的格式差异值得在互操作文档中说明。
5. **版本漂移**：本报告基于 codex 0.154.0 / dsh 0.2.2-rc.1（rc 版契约可能变动）。adapter 的事件解析应对未知事件类型宽容跳过，终态判定以「终态事件 + 进程退出」双信号兜底，降低版本升级的破坏面。
6. **压缩会话回查**：dsh 的 zstd、codex 历史版本的 zst 变体——SessionReference 指向压缩文件时，回查工具需解压能力（node 生态库现成）。

## 7. 结论与实施建议

### 7.1 可行性矩阵

| 评估项 | codex | dsh |
|---|---|---|
| headless 契约完备性 | ★★★★★（事件/终态/usage/resume/落盘全实证） | ★★★★（终态/授权/会话实证；成功路径 usage 待补） |
| 静态授权同构性 | ★★★★（沙箱档位，粒度目录级） | ★★★★★（approval never + preset，与 pi 最接近） |
| 运行门槛 | 低（环境已就绪，模型可配） | 中（需 DeepSeek key，provider 锁定） |
| 与既有架构契合 | 高（AdapterKey 路由直接容纳） | 高（且与 pi 同源，经验可迁移） |

### 7.2 实施顺序

1. **codex adapter 先行**：契约全绿、环境就绪。工作项：`CodexSubagentDefinition`（sandbox 档位声明）+ `CliCodexSubagentAdapter`（exec/resume flag 分叉、turn.completed 终态、usage 提取、rollout 定位）+ 回归测试（事件解析、终态双信号、stdin 契约断言）。
2. **dsh adapter 随后**：等 DeepSeek key 恢复补成功路径实证（usage 载体、final 成功 reason.kind），再实施 `DshSubagentDefinition` + adapter（cwd 指桶、--session-id 续接、zstd 回查）。
3. **基础设施抽提**（可选，两家落地后）：若 pi/codex/dsh 三个 adapter 的公共骨架重复明显，抽 `ExternalCliAdapterBase`（spawn 契约 + JSONL 消费 + 终态双信号 + 超时 Kill），各家只留差异三点。先重复后抽象，避免 premature abstraction。

### 7.3 验收条件（每家）

- [ ] 实弹：`delegate` → 外部引擎 one-shot 任务完成，结果脱敏入父上下文，artifact + SessionReference 可回查
- [ ] 续接：同句柄二次委派，引擎记得上一轮（codex resume / dsh --session-id）
- [ ] 失败路径：凭据/网络错误映射为结构化失败原因，不挂死、不裸泄 stderr
- [ ] stdin 契约：spawn StartInfo 断言（RedirectStandardInput + 立即 Close、stderr 排空）
- [ ] 超时：宿主策略 Kill 进程树，无孤儿进程
- [ ] 进度：`SubagentRunDetail` 快照全量定序（queued → running → session 回填 → done/failed）

### 7.4 待补实证清单

- dsh 成功路径：final 的 reason.kind 成功取值、usage 事件载体、--session-id 续接实弹
- dsh `--permission-mode` preset 枚举与语义（workspace-write 等的实际边界）
- codex `item.completed` 的 tool_call 类 item 形态（本次只读任务未触发工具）
- codex resume 的沙箱继承语义确认（-s 被拒后是否沿用原会话档位）