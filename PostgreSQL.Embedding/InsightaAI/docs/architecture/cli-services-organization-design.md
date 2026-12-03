# CLI 项目目录与命名空间重构设计（refactor/cli-services-organization）

> 状态：设计定稿，待实施
> 分支：`refactor/cli-services-organization`
> 创建：2026-12-02（Insighta，基于 explorer 子代理两轮探索 + 外部惯例调研）

## 1. 动机

`src/InsightaAI.Agent.Cli/Services/` 下 28 个文件平铺，混放了至少五类异质职责（Agent 装配、
推理能力解析、会话持久化、子代理接线、终端交互 UI）。全项目扫描后确认还有两个更大的问题：

1. **命名空间与目录脱钩**：`Apps/Chat/` 两个文件仍是 `namespace ...Cli.Services`，
   `Apps/Run` 用 `Cli.Run`、`Apps/Config` 用 `Cli.Apps.Config`，三套口径并存。
2. **UI → Services 反向引用**：`UI/EventRenderer.cs:315` 读 `Services.LiveDisplayGate.IsPaused`
   （internal static）。这是全项目唯一的"呈现层依赖服务层"静态耦合点。

## 2. 调研结论（约束设计）

- 中大型 .NET CLI（Bicep / Spectre.Console.Cli）按**技术职责**分层，不搞 feature folder；
  命令数不到 ~15 个时 feature folder 不划算。CLI 的 Commands 一命令一文件保持现状。
- CSharpier 证明小项目可扁平——本项目 28 文件已过阈值，值得分层但不预设计。

## 3. 目标结构

```
InsightaAI.Agent.Cli/
  Program.cs                        （命名空间本就是 Cli，阶段 1 仅对齐 using）
  Commands/         (8, 不动)       beta4 命令定义，约束不动
  Hooks/            (1)             仅通道无关的 hook（SubagentPassthroughHook），见 §3.1
  Localization/     (不动)          横切基础设施，被 22 文件引用，方向健康
  Extensions/       (不动)
  Models/           (5, 不动)       含 ModelReasoningCapabilityCatalog（见 §6.2）
  UI/               (11 现有 + 3 迁入)
    TerminalApprovalUi.cs           ← 自 Services/（Spectre 审批呈现）
    TerminalAskUi.cs                ← 自 Services/
    LiveDisplayGate.cs              ← 自 Services/（随迁后 EventRenderer 的
                                       using Cli.Services 可删，UI 不再依赖 Services）
  Services/
    AgentHost/      AgentFactory, IAgentFactory, AgentCreationOptions, CliHostTemplate,
                    CliAgentRuntime, LlmClientFactory, CliBootstrap, CliEnvironment,
                    AgentCapabilityOptions, ModelReasoningMiddleware, ModelReasoningResolver
    Sessions/       ChatSession, SessionTodoStore, SessionToolPermissionStore,
                    SessionPathGuard, SessionWorkDir, ProjectStore
    Subagents/      CliInsightaSubagentAdapter, CliPiSubagentAdapter, PiJsonEventReader,
                    PiProcessOptions, LocalSubagentCatalog, CliSubagentDelegationHandler,
                    ISubagentInteractionChannel（契约在此；实现归各通道目录，见 §3.1）
  Apps/
    Chat/           ChatApplication, IChatApplication, TerminalPermissionHook, TerminalSubagentChannel
    Run/            RunApplication, RunOptions, RunJsonlWriter, IpcPermissionHook, IpcAskChannel, IpcSubagentChannel
    Config/         ConfigApplication*.cs, SecretPrompter（物理不动，命名空间对齐）
```

### 3.1 审批 hook 与子代理通道的归属规则（元培拍板，2026-12-03 终版）

规则：**通道私有的实现归通道目录**；`Hooks/` 只放通道无关的 hook。
- `Apps/Chat/TerminalPermissionHook`：原 `Hooks/ToolPermissionHook`，阶段 6 曾改名 `TerminalToolPermissionHook`，
  阶段 7 去掉 "Tool"（与 IpcPermissionHook / SecurityPolicyHook / SubagentPassthroughHook 一致）并迁入 Chat——
  它由 ChatApplication 挂载、依赖 UI，是通道实现而非通道无关抽象。
- `Apps/Chat/TerminalSubagentChannel`：chat 的 ISubagentInteractionChannel 实现，自 Services/Subagents 迁入；
  从此"契约在 Services、实现在通道"是通例，Services 对通道只依赖契约。
- `Apps/Run/IpcSubagentChannel`：原 `StdioSubagentChannel`，与 IpcPermissionHook / IpcAskChannel 统一 Ipc 前缀。
- `IpcPermissionHook` 不搬 `Hooks/`：它依赖 `RunJsonlWriter`（Apps/Run 协议写锁），搬过去会让通道无关层
  反向依赖通道目录；run 的 hook 留在 Apps/Run 与 chat 的 hook 留在 Apps/Chat 对称。
- 边界：`TerminalApprovalUi` / `TerminalAskUi` / `LiveDisplayGate` 留在 UI/——它们是被两个 chat 实现
  共同组合的呈现原语，不是通道实现。

### 3.2 Agent → AgentHost（元培拍板，2026-12-03）

阶段 3 实施时发现原计划的子命名空间 `Services.Agent` 与核心类型 `InsightaAI.Agent.Agent` 撞名
（CS0118：`Services` 及 `Services.*` 内任何裸写 `Agent` 的名字查找都会先命中子命名空间，永远到不了
核心类型）。当时仅 2 处中招，但这是留给 Sessions / Subagents 后续代码的持续陷阱，故改定为 `AgentHost`。
教训：新增子命名空间前核对它与父命名空间树中已有类型是否同名。

## 4. 依赖关系现状（实测，重构后目标不变）

```
Program → Commands → Models/Localization/Services(轻) → Apps/{Chat,Run,Config}
Apps → Services（单向，重：Chat 31 / Run 24 处）
Services → Models/Localization/Extensions（不引用 Apps/UI/Commands）
Hooks ↔ Services（ToolPermissionHook→Terminal*Ui；CliHostTemplate 挂 hook，语义互指，可接受）
UI → Services.LiveDisplayGate ★ 唯一反向点，随 LiveDisplayGate 迁入 UI 消除
```

无真正循环依赖；横向耦合集中在 Services↔Hooks↔UI 的 chat 交互窄带。

## 5. 实施阶段（每阶段：三绿 → 核对 §3 无漂移 → 一 commit；构建 + 全量测试 + `.\lint-insighta.ps1` 双绿后进下一步）

| 阶段 | 内容 | 说明 |
|------|------|------|
| 1 | 命名空间统一 | Apps.Chat / Apps.Run / Apps.Config / Program.cs；纯机械改名，先做避免后续 using 混乱 |
| 2 | Services/Sessions | 6 文件 git mv + namespace |
| 3 | Services/AgentHost | 11 文件 git mv + namespace（原名 Agent，撞名改定，见 §3.2） |
| 4 | Services/Subagents | 8 文件 git mv + namespace |
| 5 | UI 三件套迁入 | TerminalApprovalUi / TerminalAskUi / LiveDisplayGate → UI/；删 EventRenderer 反向引用 |
| 6 | Hook 改名 | ToolPermissionHook → TerminalToolPermissionHook（含所有引用点） |
| 7 | 通道实现对齐 | TerminalPermissionHook / TerminalSubagentChannel → Apps/Chat；StdioSubagentChannel → IpcSubagentChannel（规则见 §3.1） |

- 一律 `git mv` 保留 blame；namespace 与目录对齐（子目录 namespace = `Cli.Services.AgentHost` 等）。
- 每阶段影响面提示：ChatApplication（31 处）/ RunApplication（24 处）引用最重；
  测试涉及 Agent.Cli.Tests、Agent.Tests、Agents.Subagents.Tests 三个项目。
- 全部完成后跑一次 `insighta chat` 实弹冒烟（审批弹出 + ask_user + /model 切换）。
- **阶段收尾核对（元培要求，2026-12-03）**：三绿后、commit 前，对照 §3 目标树逐项核对——
  本阶段文件集合与归属、每个文件的 namespace、`git diff --name-status` 识别为 R（rename 保 blame）、
  §3/§6 声明不动的目录零触碰。发现偏差先停下对齐，不在偏差上叠加下一阶段。
  阶段 1/2 已回溯核对：零漂移（21 + 21 文件，Sessions 6 文件 R095–R099）。

## 6. 明确不做（避免过度工程）

1. **Hooks/ 并入其他目录** — 承载"审批策略"架构概念，与 core SecurityPolicyHook 对照，合并负收益。
2. **ModelReasoningCapabilityCatalog 迁 Services** — 纯静态无状态、跨 6 处消费，迁移只有 diff 噪音；
   子域劈开的痛感已被 `Model` 命名前缀缓解。
3. **Services 内建 Configuration/ 子目录** — CliConfig 在 Models/、配置读取在 CliBootstrap/CliEnvironment，
   叫 `Agent/` 更诚实。
4. **TerminalInteraction/ 子目录** — Terminal 三件套本质是呈现层，放 Services 下是给错位文件开新户口；
   直接归 UI/，依赖方向更干净。
5. **ToolPermissionHook 挪 UI/** — 它是 `IToolHook`（Agent 生命周期概念）；改名后依赖方向
   Hooks → UI 反而更清晰。
6. **拆分 EventRenderer / ChatRenderer** — 代码级重构非目录级，职责边界尚可，等 UI 演进时顺带处理。
7. **feature folder** — Commands 一命令一文件，规模不到阈值。
8. **IpcPermissionHook 搬 Hooks/** — 依赖 RunJsonlWriter（Apps/Run 协议写锁），搬过去会让通道无关层反向依赖通道目录（见 §3.1）。

## 7. 风险与回滚

- 纯 `git mv` + namespace 改名，零逻辑变更；每阶段独立 commit，可单独 revert。
- 唯一逻辑接触点：阶段 5 删 EventRenderer 的 `using ...Cli.Services` 与 LiveDisplayGate 引用路径
  （静态类全名引用改为 UI 命名空间内直引）。
- 注意 C# 命名空间改名与文件移动同步：`edit_file` 禁止同文件并行编辑；跨阶段不重读旧快照。
