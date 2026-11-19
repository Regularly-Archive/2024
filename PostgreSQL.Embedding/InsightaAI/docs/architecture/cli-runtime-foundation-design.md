# CLI Agent 运行时底座重构：通道 × 策略正交 + 内核收敛

- 状态：**已确认（2026-11-13 元培逐点过目：通道改名 Terminal/Stdio、profile 拆分记录、放行档最小档、独立池不共享）**
- 日期：2026-11-13
- 前置文档：[`permission-policy-design.md`](permission-policy-design.md)（channel × policy 正交概念与 PermissionPolicy 枚举已定，本文档不重复其数据模型细节）
- 决策来源：2026-11-13 与元培讨论——chat/run 代码抄写、权限/裁剪/委派绕在一起，先搭底座再做 subagent
- 分支基线：`feat/subagent-s1-desktop` @ `62fe269`（subagent 实现存档）

## 1. 背景与问题

### 1.1 抄写清单（chat / run 各一份）

| 重复项 | chat | run | 差异 |
|---|---|---|---|
| `RegisterDelegationTool` | ChatApplication.cs | RunApplication.cs | run 版从 chat 抄，唯一实质差异是子代理模板的 ToolRegistry 来源 |
| `CreateSkillRegistry` | ChatApplication.cs | RunApplication.cs | 逐字相同 |
| `CreateMcpRegistry` | ChatApplication.cs | RunApplication.cs | 逐字相同 |
| `CreateSummaryService` | ChatApplication.cs | RunApplication.cs | run 版多 `--secondary-model` 校验 |
| `AskUserTool` 注册 | 内联 Spectre lambda | 构造注入 IpcAskChannel | 语义相同、构造方式完全不同 |
| 审批 hook | `ToolPermissionHook` | `IpcPermissionHook` / 默认无 | 三态散在两个 Application |

### 1.2 根因

「宿主是什么形态」没有被抽象成一个东西——每个能力（审批、ask_user、委派装配、工具裁剪）都在两个 Application 里各自展开一遍。同时权限维度散落在多处（`EnableInteractiveToolPermission` 布尔、`RunPermissionMode` 枚举、裁剪名单、hook 有无），正交关系靠约定不靠结构。

### 1.3 已对齐的方向（2026-11-13 讨论）

1. 主/子 agent 共同注册一套工具集（host 池为唯一事实来源）
2. 子代理禁止二次套娃：委派族在**投影层消失**，而非注册后黑名单排除
3. 子代理工具集 = definition 声明 ∩ host 池（正向白名单，现状已是交集，补委派族显式减除）
4. 交互性是唯一宿主变量：要不要问、怎么问由（通道 × 策略）派生，其余内核共享
5. 子代理现状（静默执行）形式化为 `SubagentApprovalPolicy` 选项（第三阶段），不是半成品
6. 父子代理不共享工具实例与文件读写状态（独立池，详见 §3 CreateHostToolPool）
7. 工具分档：agent 自身的无副作用工具**默认放行**（whereami、todo_write 等），不进审批名单、不被非交互裁剪误伤（详见 §2.1）
8. profile run 长期拆出本协议（详见 §5.1，低优先级，本档不实施）

## 2. 概念模型

两轴正交（继承 permission-policy-design.md §3）：

```
通道 channel：  Terminal（chat 入口，终端交互）| Stdio（run 入口，JSONL 管道协议）
                —— 入口固有属性，不可选
策略 policy：   PermissionPolicy.Default 逐次审批 | FullAccess 无人值守 —— 宿主/用户可选
```

命名注记：run 协议本身也经 CLI 命令（`insighta run`）暴露，「Cli/Ipc」会被误读为两种入口方式。
此轴的真实含义是**交互对端**——终端前的人类 vs 管道另一端的宿主程序，故以交互通道的物理载体命名。

组合矩阵派生一切交互设施：

| | Default | FullAccess |
|---|---|---|
| Terminal（chat） | `ToolPermissionHook` + 终端 AskUser | 无审批 hook + no-op AskUser，自主运行 |
| Stdio（run） | `IpcPermissionHook` + IPC AskUser | 无审批 hook + no-op AskUser，自主运行 |

**不变量**（与 permission-policy-design.md §6 一致）：

- `SecurityPolicyHook` 任何组合下无条件挂载，不可被 allowAlways 短路
- 工具可用性由 profile / capability 决定，与通道、策略两轴正交（FullAccess ≠ 裁剪；Step 3 后裁剪名单已删，run 恒全量池）
- `AskUserTool` 是宿主域工具：注册与 no-op 退化都在宿主侧（底座类），AgentFactory 不知道 ask_user 的存在

**KISS 决策**：两轴均为枚举，底座方法直接以参数传递（`channel, policy`），**不**新建 HostSurface 聚合对象；后续轴增多时再收拢。

### 2.1 工具三档（默认放行档是本次新增的设计）

| 档 | 成员（初始） | Default 审批 | FullAccess | deny_list 底线 |
|---|---|---|---|---|
| **放行档**（AgentOwn） | whereami、search_memory、write_todo | 放行 | 放行 | 仍拦 |
| **审批档**（Sensitive） | bash、write_file、edit_file、read_file、web_fetch、capture_screen | 逐次审批 | 放行 | 仍拦 |
| 其余（只读/元工具） | glob、grep、web_search、read_image、skills/mcp/memory 族… | 放行 | 放行 | 仍拦 |

> 原「非交互裁剪（run 过渡态）」列已随 Step 3 删除裁剪名单而移除（run-channel-policy-convergence-design.md D3/选项 A）：run 恒为全量 host 池，工具收窄由 profile / capability 表达。

- **定义**：放行档 = 管理 agent 自身会话状态、或只读自省的工具，无外部副作用。它们不写会话目录外的文件系统、不触碰网络与进程（search_memory 只读用户自己的记忆库，信任域与会话相同），任何通道/策略/模式下都直接执行。
- **实现落点**：core 层 `AgentOwnToolNames` 具名常量集（与 `DelegationToolNames` 同级）。**2026-11-19 接线完成**：`IpcPermissionHook.RequestAsync` 与 `SubagentPassthroughHook` 显式消费该常量集豁免审批（此前仅 chat 审批名单不含该档，run IPC 全量 gate 与本设计不符）；chat 侧按敏感名单构造天然合规。
- **ask_user 不入档**（2026-11-19 评估）：它的豁免理由是协议冗余（自身即 ask.request 用户交互通道，审批是套娃），不是无副作用；且它是宿主域工具，可用性随策略变化（FullAccess no-op / 子代理声明制），与本档「MUST NOT trim」契约冲突。名字单一事实源为 `AskUserTool.ToolName`，两个 hook 的豁免 guard 保持独立。
- **顺带收益**：write_todo 在 run 可用，desktop run 会话的 todo 面板实时数据源问题（#35 验收时发现的「非 IPC 模式无实时事件」）彻底消解——run 已无非 IPC 形态。
- 成员扩展按需逐个评估，不做「按效果自动判断」的魔法。search_memory 已于 2026-11-19 评估入档（元培拍板）；list_skills / list_mcp_tools 仍待评估。
- **改名记录**：todo_write → write_todo（2026-11-19），与 write_file / read_file / edit_file 的 verb_object 惯例对齐；`TodoToolNames.Write` 常量值、三个 prompt 资产与全部消费点同批更新。

## 3. 底座类设计

### 3.0 依赖注入边界（2026-11-13 元培：尽量 DI 化，便于维护与替换）

| 组件 | 处理 |
|---|---|
| `CliAgentRuntime`、`ISubagentDefinitionStore`（Program.cs 已注册）、`CliPiSubagentAdapter`（仅依赖 storage） | **DI 单例**（Program.cs 注册），底座从容器解析 |
| `CliInsightaSubagentAdapter`（持有 per-session template）、`CliSubagentDelegationHandler`（持有 userId） | 组装**收敛到底座一处**受控工厂（现状是两个 Application 各 new 一遍） |
| adapter 完全单例化（template 挪到 SubagentInvocationContext 传递） | **第三阶段**——需动 `ISubagentAdapter` 契约（core 库），与 subagent 重构同批 |

### 3.1 AgentCapabilityOptions（能力开关，2026-11-13 元培确认）

主/子 Agent 共用的能力对象，挂在 `AgentCreationOptions`；子代理模板 `subagent.json` 的 capabilities 字段映射到此。目标：子代理裁剪（skills/mcp/memory/规划/AGENTS.md）缩减 token 成本。

```csharp
public sealed record AgentCapabilityOptions
{
    public bool UseSkills { get; init; } = true;       // SkillRegistry 注册 + Layer 4A 注入
    public bool UseMcp { get; init; } = true;          // McpRegistry 注册 + Layer 4C
    public bool UseMemory { get; init; } = true;       // 仅约束长期记忆：MemoryTool 族工具 + 记忆注入
    public bool UsePlanning { get; init; } = true;     // todo_write + Layer 4E；后期 goal 同属此档
    public bool UseProjectInstructions { get; init; } = true;  // AGENTS.md（Layer 2）
}
```

设计约束（元培拍板）：

- **能力层只描述「应不应该」**：纯开关；自定义提示词内容（CustomInstructions）不在此层，留在 `AgentCreationOptions`（现状位置不变）。**不做系统提示词覆盖**（Override 方案否决——pi CLI 实践发现的问题点）。
- **记忆双维度**：`UseMemory` 仅约束**长期记忆**（MemoryTool 族：save/update/delete/search/get_user_profile + 记忆注入）；**会话内记忆**（SessionMemoryHook 快照/自动抽取）不受此开关控制，保持现状。
- Layer 1（core-instructions.txt）恒在，任何开关不影响。
- 裁剪语义沿用现有机制：开关 false ⇒ 对应工具进 `AgentConfig.ExcludedToolNames` + registry 不注册 + Layer 4 清单不注入（todo 的注入已随工具注册联动，其余对齐此模式）。

### 3.2 底座类

新增 `Services/CliAgentRuntime.cs`（chat / run 共用装配内核，DI 单例）：

```csharp
public sealed class CliAgentRuntime
{
    // 依赖：CliConfig / AuthConfig / IMessageStorage / IAgentFactory / LlmClientFactory

    /// <summary>
    /// 全量工具池。**每次调用返回独立实例**（含独立的 FileReadState 等工具内状态）：
    /// 主 Agent 与子代理不共享工具实例；委派链为每次子代理调用再取新池。
    /// 依据：子代理是独立会话与独立上下文，共享可变工具状态会引入隐式耦合
    /// （如 edit_file 读到另一会话留下的过期缓存）；独立池完全隔离、可推理，
    /// 代价仅为每次 12 个工具实例的构造，可忽略。
    /// </summary>
    ToolRegistry CreateHostToolPool();

    /// <summary>主 Agent 工具投影。run/chat 均为全量池；工具收窄由 profile / capability 表达（Step 3 后无裁剪名单）。</summary>
    ToolRegistry ProjectMainRegistry(ToolRegistry pool, RunEntryMode mode);

    /// <summary>委派链装配（单份）：adapter + dispatcher + handler + 两个委派工具。
    /// 子代理工具集来自**独立新建的池实例**（静态预授权与主 Agent 裁剪正交；
    /// 状态隔离见 CreateHostToolPool）。</summary>
    void AttachDelegation(ToolRegistry target, AgentCreationOptions template);

    /// <summary>按组合派生 AskUserTool：TerminalAsk / StdioAsk / NoOpAsk 三实现。</summary>
    void AttachAskUser(ToolRegistry target, InteractionChannel channel, PermissionPolicy policy);

    /// <summary>按组合派生审批 hook 挂载：Default 按通道挂，FullAccess 不挂。</summary>
    void AttachApprovalHooks(Agent agent, InteractionChannel channel, PermissionPolicy policy);

    // 单份构造（从两个 Application 提取，签名取并集）：
    SkillRegistry CreateSkillRegistry();
    McpRegistry? CreateMcpRegistry();
    ISummaryService CreateSummaryService(AuthConfig auth, string? modelReference = null, string? secondaryModel = null);
}
```

枚举归属：

```csharp
// InteractionChannel：入口固有属性（Cli 层）
// Terminal = chat（终端前的人类是交互对端）；Stdio = run（管道对端的宿主程序）
public enum InteractionChannel { Terminal, Stdio }

// PermissionPolicy：见 permission-policy-design.md §4.1（Default / FullAccess）
```

AskUser 三实现：

| 实现 | 行为 | 现状 |
|---|---|---|
| `TerminalAskUser` | Spectre SelectionPrompt / MultiSelectionPrompt | chat 内联 lambda 提升为具名类 |
| `StdioAskUser` | IpcAskChannel JSONL 往返 | 现有 `IpcAskChannel` 包装 |
| `NoOpAskUser` | 立即返回「无人值守环境，无法询问用户，请基于现有信息自行决策」 | 新增（permission-policy-design.md §5.2 方案 A） |

## 4. 子代理投影统一（第三阶段实施，底座预留函数）

统一投影函数（底座持有，`CliInsightaSubagentAdapter` 与 `RunApplication.CreateProfileToolRegistry` 共用）：

```
SubagentTools(definition, pool) = definition.toolNames ∩ pool − DelegationToolNames.All
```

- 委派族在投影层消失：子代理 registry 中不存在 delegate/delegate_batch，`AgentConfig.ExcludedToolNames` 的委派族条目随之删除（黑名单 → 结构保证）
- `ExcludedToolNames` 仅保留 capabilities 开关（skills / mcp / memory / todo 组）
- 深度限 1 由「投影层不存在委派工具」结构性保证，不再依赖名单同步

## 5. 第三阶段接口位：SubagentApprovalPolicy（本档不展开实现）

```csharp
public enum SubagentApprovalPolicy
{
    /// <summary>现状：子代理静默执行（静态预授权）。默认值。</summary>
    Silent,
    /// <summary>子代理审批与 ask 经父代理交互通道透传，最终由用户决策。</summary>
    Passthrough
}
```

- 挂 `AgentCreationOptions`（父代理级声明），per-definition 覆盖留 SubagentDefinition 可选字段（后续）
- 技术路径：子代理同步执行 ⇒ 子代理审批 hook / AskUserTool handler 可同步委托父代理 ask 通道
- IPC 帧加 `source: "subagent:<id>"` 字段（desktop 旧版忽略未知字段，向后兼容）；chat 弹窗标题带子代理身份
- 无通道退化：声明 Passthrough 但通道缺失 ⇒ 降级 Silent + Warning 日志（非放大权限；run 过渡态已随 Step 3 删除，现有入口均有通道，该分支仅防未来新入口）
- 决策记录：透传决策（allow/deny）落子代理会话（审计），随 hook 自然行为

### 5.1 profile run 的长期拆分方向（低优先级，记录不做）

`--profile` 当前与显式 Default 策略互斥（profile 隐含 FullAccess，见 run-channel-policy-convergence-design.md D2），本质上是「一组运行 Agent 的参数」捆绑成了独立入口。
长期方向（二选一，本档不实施）：

- **方案 a**：profile 降级为参数组——`--profile` 解析为 `AgentCreationOptions` 增量后传给标准 run 协议，入口行为与普通 run 一致
- **方案 b**：独立命令 `insighta subagent run --id xxx`，把「以子代理身份运行」从 run 协议中分离

影响：Step 3 收束时互斥条件改为「显式 Default + profile」（无策略时 profile 归一化 FullAccess），不为它设计过渡态；拆分完成后 run 协议只剩单一形态（Stdio × policy 矩阵）。

## 6. 实施计划

### Step 1 · 内核收敛（零行为变化）

- 四个 Create* / AttachDelegation 提取进 `CliAgentRuntime`，chat / run 改调用
- `RegisterDelegationTool` 单份化：委派模板统一取 host 池（run 现行为已是，chat 不变）
- 验收：全量测试绿；行为无变化

### Step 2a · PermissionPolicy Phase 1 + 放行档（permission-policy-design.md §7）

- 枚举 + JSON converter、`AgentCreationOptions.PermissionPolicy`、`RunRequest.PermissionPolicy`（`CliConfig.permission_policy` 未落地——策略刻意不入 config.json，见 permission-policy-design.md §4.5）
- 解析链：`run --permission-policy > Default`（两级；config.json 不参与，Step 2a 实施时拍板）
- `AgentFactory` 审批 hook 条件加策略判断；底座 `AttachApprovalHooks` / `AttachAskUser` 消费策略
- **放行档落地（§2.1）**：core 层 `AgentOwnToolNames` 常量集（whereami、todo_write）；过渡态裁剪名单已于 Step 3 整体删除，run 恒全量池（todo_write 天然可用）
- CLI：run / chat 增 `--permission-policy`；FullAccess + 空 deny_list 输出 Warning 日志
- 测试：2 策略 × 2 通道矩阵 + 放行档不被裁剪断言
- 验收：实弹三路（chat Terminal Default / run Stdio Default / run Stdio FullAccess）

### Step 2b · AgentCapabilityOptions（§3.1）

- 能力对象 + `AgentCreationOptions` 挂载；子代理 capabilities 字段映射
- 底座装配按开关裁剪：SkillRegistry / McpRegistry 注册、todo 工具、MemoryTool 族、AGENTS.md
- `UseMemory` 仅约束长期记忆维度（会话内记忆不动，§3.1）
- 测试：开关矩阵（全开 / 全关 / 单关）断言 registry 内容与 Layer 4 注入
- 验收：子代理模板带 capabilities 的实弹裁剪会话，提示词长度对比

### Step 3 · Phase 2 收束（permission-policy-design.md §Phase 2）

- **已实施（2026-11-13，决策与细节见 run-channel-policy-convergence-design.md D1–D8）**
- 非 profile run 恒 Stdio 通道：工具集恒全量池；ask_user 按策略二选一（Default 真 IPC ask / FullAccess no-op）
- `RunPermissionMode` 枚举与 `RunRequest.Permission` 移除；`CreateNonInteractiveRunToolRegistry` 与裁剪名单删除
- Default 且无宿主（stdin 未重定向）启动即快速失败（D4）；stdin-task 允许性按策略换键（D5）
- profile 与显式 Default 策略互斥（隐含 FullAccess，无策略时归一化 FullAccess，D2）
- desktop「忘传 permission 静默退化」陷阱消除；验收：全量测试绿（desktop 实弹回归待办）

### Step 4 · 第三阶段（独立规划，不在本档验收范围内）

- 子代理投影统一（§4）+ `SubagentApprovalPolicy`（§5）+ profile 拆分（§5.1，若届时拍板）
- adapter 完全单例化：template 挪到 `SubagentInvocationContext` 传递（§3.0 第三行），动 `ISubagentAdapter` 契约

## 7. 风险与注意事项

| 风险 | 评估 | 对策 |
|---|---|---|
| 父子共享工具实例（含 `FileReadState` 读缓存）的隐式耦合 | **已决策不共享**（2026-11-13）：子代理是独立会话与独立上下文，共享可变状态（如 edit_file 读到另一会话留下的过期缓存）不可推理 | `CreateHostToolPool()` 每次返回独立实例；委派链为每次子代理调用新建池；代价为 12 个工具实例构造/次，可忽略 |
| desktop 协议兼容 | Step 2/3 新增 `--permission-policy` 参数与 run.started 元数据字段 | 旧 desktop 忽略未知字段；Phase 2 已删 `RunPermissionMode`（2026-11-13 实施），desktop 需同批移除 `--permission-mode` 并改传 `--permission-policy`（见 run-channel-policy-convergence-design.md §6） |
| chat `RegisterDelegationTool` 依赖 `AgentFactory` 装配的全量 registry（AgentFactory.cs:170/463 两处调用点） | 提取后签名变化 | 两处调用点同步改走底座 |

## 8. 关联文档

- [`permission-policy-design.md`](permission-policy-design.md) — PermissionPolicy 数据模型 / 安全考量 / CLI 参数（本文档 Step 2-3 的实施细节以它为准）
- [`agent-invocation-design.md`](agent-invocation-design.md) — 子代理静态预授权语义
- [`../handoff/2026-11-12-run-delegation-handoff.md`](../handoff/2026-11-12-run-delegation-handoff.md) — run 委派放开的问题定位与方案 A
