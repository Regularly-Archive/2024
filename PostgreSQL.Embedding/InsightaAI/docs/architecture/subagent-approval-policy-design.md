# SubagentApprovalPolicy 细化设计（第三阶段 ③）

> 状态：**v1 run 侧已实施 + 实弹通过**（2026-11-16；步骤 1-5 + 12 项新测试，四套全绿；run IPC 实弹 PASS）
> 修订：2026-11-16 D5 推荐由 a 改 b——chat 终端 Live 嵌套冲突分析见 §6（元培质询串行边界后核实）
> 修订：2026-11-16 D2 由 run flag 改 **config 继承**——子代理治理是 Insighta 内部控制策略，
> 不是宿主任务级授权，run 协议不携带（元培拍板）；与 PermissionPolicy 的差异原则见 §2
> 拍板记录：D1-D7 全部已定（D1-D4 按推荐、D5=b、D6 自然持久化复用基础设施、D2 修订 config 继承、D7 不加 run.started 字段）
> 实弹：2026-11-16 workbuddy/auto，父 delegate→explorer 子 glob，标记帧 source=subagent:explorer
> + invocationId 正确，父帧无标记，应答路由命中，run.completed（tools/verify-subagent-passthrough.py）
> **chat 侧 D5=b 已实施**（2026-12-02，commit 2465fb4，分支 feat/chat-passthrough）：
> TerminalSubagentChannel + TerminalApprovalUi/TerminalAskUi 抽取复用 + LiveDisplayGate
> （Pause/Resume 门控 + Volatile 状态）；审批依次排队弹出（元培拍板：终端是过渡性产物，
> 排队即可）；实弹 PASS——delegate reviewer 审批透传 + 排队 + 单帧无叠影 + 碎片行消除
>（行缓冲 DrainBufferedLines）；pi-coder review 1 Major/2 Minor/6 Nit 全处置；测试
> Cli 290 / Agent 607 / Subagents 96 全绿。§6 的 Live 嵌套冲突由 LiveDisplayGate 化解。
> 上游：`cli-runtime-foundation-design.md` §5（接口位与原则）、`agent-invocation-design.md`（静态预授权语义）
> 前置：① 正向投影（55ca548）、② adapter 单例化（2e43b62）已落地；本文是第三阶段最后一块。

## 1. 背景与目标

现状：子代理静态预授权——`EnableInteractiveToolPermission = false`（adapter 硬编码），无审批钩子，
descriptor 声明的 ask_user 以 no-op 承接，`SecurityPolicyHook`（deny_list）是唯一安全线。

问题：子代理执行高风险工具（bash / write_file / edit_file）时用户无感知、无否决权；
而父代理此刻正阻塞在 delegate 工具结果上，它自己的审批通道完全空闲。

目标：新增 `Passthrough` 档——子代理的工具审批与 ask_user 经**父代理的交互通道**透传，
最终由用户决策。`Silent` 为默认值，保持现状零变化。

非目标（本期不做）：
- per-definition 覆盖（`SubagentDefinition` 可选字段，留后续）
- pi 外部引擎透传（无钩子注入面，见 §7）
- 子代理会话消息中记录"审批人"字段（审计增强，留后续）
- chat 终端 Passthrough（D5=b：Live 嵌套冲突，留后续；分析见 §6，设计要点已保留）
- config 命令面（get/set 白名单 + 双语资源 + JSON 投影）——元培手动加，读取侧已落地

## 2. 数据模型与挂载

```csharp
// core：InsightaAI.Agents.Subagents.Invocation（纯枚举，零依赖）
public enum SubagentApprovalPolicy
{
    /// <summary>现状：子代理静默执行（静态预授权）。默认值。</summary>
    Silent,
    /// <summary>子代理审批与 ask 经父代理交互通道透传，最终由用户决策。</summary>
    Passthrough
}
```

- **放 core Subagents 包**【D1 已定】：未来 per-definition 可选字段在 core，枚举先落 core
  避免届时搬家；CLI 已引用该包，无反向依赖。
- **config 继承**【D2 修订，2026-11-16 拍板】：`CliConfig.SubagentApproval`
  （JSON 键 `subagent_approval`；CliConfig 序列化自带 `JsonStringEnumConverter(CamelCase)`
  → 落盘 "silent"/"passthrough"，零额外转换器）。解析链两级 **config > Silent**。
  **无 run flag、无 RunRequest 字段、无 AgentCreationOptions 字段**——adapter 直接读
  `template.Config.SubagentApproval`。子代理治理是 Insighta 内部编排细节，宿主不需要
  per-run 控制它；将来若确需 per-run 覆盖，加 flag 是向后兼容的扩展，现在不做。
- **与 PermissionPolicy 不同待遇的原则**（记录以免重 litigate）：PermissionPolicy 入 config
  的危险在于全局默认可能**静默放宽**安全姿态（宿主忘传 → full-access → 无人值守），故刻意
  不入 config（CliConfig.cs 注释在案）；SubagentApprovalPolicy 的基线是 Silent（静态预授权），
  config 无论怎么设**只能从基线收紧**（passthrough = 更多用户控制），不存在静默放宽方向。
  两者不同待遇有原则可循，不是双标。
- profile run：隐含 FullAccess，无通道 → Passthrough 声明自动降级 Silent（§7），不新增互斥报错。

## 3. 通道抽象与注入路径

### 3.1 ISubagentInteractionChannel（CLI 层，已实施）

```csharp
public interface ISubagentInteractionChannel
{
    /// <summary>审批覆盖的工具集；null = 全部工具（与父通道同口径，D4）。</summary>
    IReadOnlyList<string>? ApprovalTargetTools { get; }

    Task<ToolHookResult> RequestApprovalAsync(
        string subagentId, string invocationId, string toolName, string arguments, CancellationToken ct);

    Task<string> AskAsync(
        string subagentId, string invocationId, string question, string[]? choices, bool multipleSelect, CancellationToken ct);
}
```

- **实施精化**：invocationId 经方法参数按 invocation 传递（钩子按 invocation 构造），
  不塞进 source 字符串（D3）。Stdio 实现不消费 ct——底层 IPC 是超时制 + CancelAll
  fail-closed，与父路径完全一致；ct 为未来终端实现预留。
- `StdioSubagentChannel`（run，**v1 唯一实现**）：包装父代理的 `IpcPermissionHook` /
  `IpcAskChannel` **共享实例**，`ApprovalTargetTools = null`（run 父审批本就是全工具）。
- `TerminalSubagentChannel`（chat，**后续项**，D5=b）：`ApprovalTargetTools` = 父
  `ToolPermissionHook` 同款六工具名单；提示标题带子代理身份。并发约束见 §6。

**共享实例的可行性**（run）：`IpcPermissionHook._pending` 按 Guid id 键控、`RunJsonlWriter`
有写锁——父代理并行工具与子代理帧交错天然安全；stdin reader 的 `TryCompleteLine` 路由
**零改动**即可命中子代理 pending；EOF/取消时 `CancelAll` 天然覆盖子代理请求。
已由 `Shared_Hook_Should_Route_Parent_And_Child_Requests_Independently` 测试锁定。

### 3.2 载体：CliHostTemplate 扩展，core 契约不动（已实施）

```csharp
public sealed record CliHostTemplate(
    AgentCreationOptions Template,
    ISubagentInteractionChannel? Channel = null) : ISubagentHostTemplate;
```

- policy **声明**经 `template.Config.SubagentApproval` 读取（config 继承，无 options 字段），
  channel **实体**在 CliHostTemplate——core `SubagentInvocationContext` / `ISubagentAdapter` 零改动。
- `CliAgentRuntime.AttachDelegationTools(target, template, channel = null)` 可选参，
  打包进 `CliHostTemplate`。run 调用点按策略传通道或 null；chat 两处调用点
  （ChatApplication :178 / :474）v1 恒传 null（可选参默认值，调用点零改动），签名兼容后续接入。

### 3.3 run 时序调整（已实施）

原状：`ipcAsk` 在 AttachDelegationTools 之前创建，但 `ipcHook` 在 agent 创建之后——通道实体凑不齐。

改法：`ipcHook` 创建上移到 Default 分支（与 ipcAsk 并列）；`agent.AddHook(ipcHook!)` 保持
创建后原位（null 包容符处理跨分支流分析）。AttachDelegationTools 在 hook+ask 齐备时传
`new StdioSubagentChannel(ipcHook, ipcAsk)`，FullAccess 传 null。行为无变化，纯时序重排。

### 3.4 source 感知面（已实施）

- `RunJsonlWriter.PermissionRequestAsync / AskRequestAsync` 增可选 `string? source = null,
  string? invocationId = null`（ct 保持末位）→ 非 null 时写入 envelope 同名字段，null 省略，
  主代理帧字节级不变。
- `IpcPermissionHook`：逻辑提取为 `public RequestAsync(toolName, arguments,
  source = null, invocationId = null)`；接口方法委托无标记路径。ask_user auto-Allow
  守卫随逻辑移入 RequestAsync，父子两路同受保护。
- `IpcAskChannel`：**重载而非可选参**——`AskUserTool(ipcAsk.AskAsync)` 是方法组绑定，
  C# 方法组转换不考虑可选参数，加可选参会破坏父注册点。三参版委托五参版
  （source: null, invocationId: null），父路径零变化。

## 4. 子代理装配（adapter 改动，已实施）

### 4.1 EnableInteractiveToolPermission 保持 false——不翻转

翻转会让 AgentFactory 挂**终端** ToolPermissionHook（run 场景错误）、改变 TodoInjection
策略与并行语义。子代理的"交互性"由注入的 passthrough 钩子提供，与该开关无关；
开关继续表达"子代理无独立 UI"。

### 4.2 审批注入：创建后 AddHook（AgentFactory 零改动）

```csharp
using var agent = await _agentFactory.CreateAsync(options, ct);
if (passthroughActive)   // Config.SubagentApproval == Passthrough && channel != null
    agent.AddHook(new SubagentPassthroughHook(channel, definition.Id, request.Context.InvocationId));
```

钩子链顺序：`SecurityPolicyHook`（factory 内先挂）→ `SubagentPassthroughHook`；
Deny 立即返回（Agent.CheckToolPermissionAsync），deny_list 不可绕过。

`SubagentPassthroughHook : IToolHook`：
- `TargetTools = channel.ApprovalTargetTools`（null = 全工具）
- `EvaluateWhenToolAlwaysAllowed = false`（allowAlways 短路，与父代理同语义）
- ask_user 显式 auto-Allow（与 IpcPermissionHook 同款防套娃）
- 其余委托 `channel.RequestApprovalAsync(subagentId, invocationId, toolName, arguments, ct)`

**审批范围跟随父通道口径**【D4 已定】：run 全工具（chat 后续接入时为六工具名单）——
"与父代理同一把尺子"。

### 4.3 ask_user 注入：no-op 分支换 handler

`CreateRestrictedToolRegistry` 增 approvalChannel + invocationId 参数。descriptor 声明
ask_user 时：passthrough 激活 → `AskUserTool((q,c,m) => channel.AskAsync(definition.Id,
invocationId, q, c, m, CancellationToken.None))`；否则保持 no-op。未声明 ask_user 的
descriptor 不获得询问能力（白名单语义不变）。

### 4.4 降级 Warning

`Config.SubagentApproval == Passthrough && channel == null` → `Console.Error.WriteLine`
警告（与 RunApplication 的 FullAccess 空 deny_list 警告同款 stderr 模式），子代理按
Silent 执行。每次 invocation 各警告一次（delegate_batch 多路会重复，可接受）。

## 5. IPC 协议变更

| 帧 | 变更 | 兼容性 |
|---|---|---|
| `permission.request` | 可选 `source`（`"subagent:<definitionId>"`）+ 可选 `invocationId` | 主代理帧省略两字段，零变化；旧 desktop 忽略未知字段 |
| `ask.request` | 同上 | 同上 |
| `permission.response` / `ask.response` | **不变** | Guid id 全局唯一，路由天然命中子代理 pending |
| `run.started` | **不变**【D7 已定：不加】 | config 继承后"漏传自检"动机消失，纯可观察性不值得协议面 |

- source 用 definitionId（稳定可读），并行同 definition 实例（delegate_batch 两个 reviewer）
  靠独立 `invocationId` 字段区分【D3 已定】。
- desktop 现有应答流程**无需改动即可回答子代理帧**；source 身份展示是 desktop 后续工作，
  不阻塞 CLI v1 发布。
- 超时/EOF：共享实例 `CancelAll` 覆盖子代理 pending——审批 fail-closed Deny、
  ask 降级 UnansweredNote；子代理请求沿用同一 `IpcPermissionTimeout`（10 分钟）。

## 6. chat 终端并发：为什么 v1 不做（D5=b）

### 6.1 嵌套冲突——串行边界救不了

已知约束：Spectre `Live`（delegate 进度窗口）不能与 `SelectionPrompt` 并行拥有终端。
当初 chat 工具执行改串行（2026-08-21），解决的是**顺序冲突**：前一个工具的 Live 未收束，
后一个工具的审批提示就弹出；消费端按 ToolEnd 节奏放行下一个工具，两者错开。

子代理审批是**嵌套冲突**，不同类：它发生在 delegate 这**一个**父工具调用内部，
此刻进度 Live 正合法活跃；父代理必须等子代理跑完才能收束 ToolEnd，把提示推迟到
ToolEnd 之后就是死锁。**串行边界管不到"工具内部"**——这不是旧问题复发，是新冲突类。

### 6.2 完整支持（方案 a）的真实成本

核实：`ToolProgressWindow`（UI/ToolProgressWindow.cs）现只有 Begin/Apply/Complete/Render，
**无暂停面**；Live 循环在消费层。方案 a 需要：

1. Live 持有层的暂停/恢复机制（channel 经回调消费）
2. **全局提示锁** `SemaphoreSlim(1)`：delegate_batch 并行子代理之间、父子之间的终端提示
   全部串行化（chat 父代理串行执行工具，await delegate 期间自身不会弹提示，锁主要约束并行子代理）
3. 一个子代理弹提示时其他子代理仍在产进度：窗口状态锁内继续更新、渲染暂停、恢复显示最新
4. 提示队列排空前保持暂停，防 Live 反复暂停/恢复闪烁
5. **真实交互终端回归**——而既有"串行 + Live + SelectionPrompt"组合本身尚未完成实机回归
  （AGENTS.md 2026-08-21 遗留），在未验证地基上叠新机械，风险复利

### 6.3 决策：v1 仅 run，chat 留后续

- chat 不建终端通道（AttachDelegationTools 可选参默认 null）→ adapter 走 §7 既有降级路径
  （Silent + Warning），**零特判**。config 继承后 chat 与 run 读同一个值，chat 支持落地时
  无需新增配置入口。
- run/desktop 是子代理可观察性的主宿主（SubagentRunCard 线）；b 是把自然顺序显式化。
- 后续项启动时按 §6.2 清单实施，并先补既有串行 + Live 组合的实机回归。

## 7. 降级与安全不变量

- `Passthrough && channel == null` → **Silent + Warning**（stderr）。
  触发场景：run FullAccess、chat（v1 不建终端通道，D5=b）、profile run、未来无通道新入口。
- 降级语义澄清：相对"用户期望审批"这是放宽（故必须 Warning），但 Silent 是静态预授权
  基线（descriptor 白名单已授权），**不是基线之上的权限放大**——与底座 §5 表述一致。
- `SecurityPolicyHook` 无条件挂载（TargetTools=["bash"]、`EvaluateWhenToolAlwaysAllowed = true`），
  passthrough 与 allowAlways 均不可绕过 deny。
- pi adapter 恒 Silent：外部引擎无钩子注入面，policy 只影响 Insighta 子代理。
- 深度限 1 不变：委派族由正向投影结构性移除，passthrough 不触碰。
- Silent 默认 → 现有行为与测试零变化（已验证：四套全量回归绿）。

## 8. AllowAlways 与审计

- AllowAlways 落**子代理自己的** `_alwaysAllowedTools` + 子会话 permissions.json
  （factory 的 seeding / 持久化按 SessionId 天然工作）。子会话按 invocation 新建 →
  一次性场景持久化收益小但无害；显式会话复用（Context.SessionId）时受益。
  保持自然行为，不特判【D6 已拍板 2026-11-16：复用现有基础设施，同会话同授权身份，
  与父代理语义一致；invocation 级禁持久化备选经评估不采纳——需新增 options 字段 +
  factory 闸口，一致性损失大于隔离收益】。
- 审计：审批决策随钩子结果进入子会话事件 / messages.jsonl（hook 自然行为）；
  帧带 source / invocationId 供宿主侧审计。子会话消息加"审批人"字段留后续。

## 9. 测试计划与落地状态

**回归基线（已验证）**：Silent 默认，四套全量绿——Cli 205/205、Subagents 82/82、
Orchestrator 51/51、Agent 479/479。

**已落地（12 项新测试）**：
- RunSubagentApprovalTests（10 项）：主代理帧省略 source/invocationId（字节级兼容）；
  子代理帧双字段标记；通道审批/ask 标记 + 应答路由；父三参 ask 路径保持无标记（方法组兼容面）；
  共享实例父子请求独立路由（先答子后答父，互不串扰——delegate_batch 并行基础）；
  CancelAll fail-closed（Deny / UnansweredNote）；超时 Deny；
  PassthroughHook ask_user 直通无帧、身份委托、scope 镜像、allowAlways 短路语义
- CliInsightaSubagentAdapterTests（+2 项）：Passthrough+通道 → ask_user 经父通道透传
  （subagentId/invocationId/question 正确）；Passthrough+无通道 → 降级 no-op、Silent 执行完成

**实弹（已通过，2026-11-16）**：workbuddy/auto，父 delegate → explorer 子 glob，
标记帧 source=subagent:explorer + invocationId 正确，父帧无标记，应答路由命中，
run.completed（驱动：tools/verify-subagent-passthrough.py，自动 allow + 帧记录）。

**desktop E2E（已通过，2026-11-16）**：元培更新全局 CLI 后经 desktop 跑同一任务，
子代理 glob 审批弹窗正常弹出；点 AllowAlways → 子会话 80c50d88368c permissions.json
落盘 alwaysAllowed:["glob"]（D6 自然持久化实弹验证）；子会话链接完整
（parent_session_id=b89a6f9ce4ab，parent_invocation_id=父 delegate 调用 id）；
glob 执行 14 文件、子代理收敛、父代理收到 delegate 结果并正确汇总。

**多子代理 desktop E2E（已通过，2026-11-16）**：delegate_batch 并行 reviewer（glob 计数）
+ explorer（_sequence code review），父会话 b89a6f9ce4ab 复用：
- 并行实证：两子会话 created_at 相差 33.6μs（03:55:31.7671211 / .7671547），执行窗完全重叠
- 链接：同一 parent_invocation_id（toolu_3aff07c56bde4458a259579b），invocation_id 各异
- 授权隔离：父 [delegate, delegate_batch, whereami] / reviewer [glob] / explorer [glob, read_file]
  三份 permissions.json 互不污染（D6 现场验证）
- allowAlways 短路实证：explorer 首次 read_file 等审批 2s，二次调用 0s 直接执行（无帧）
- 交错审批路由正确：两子代理 glob 审批同窗到达、按 id 各自命中
- 成果：reviewer 14 文件计数正确；explorer 发现真实竞态——_sequence 的 Interlocked.Increment
  在 CreateEnvelope（锁外），与 WriteAsync 写锁之间存在窗口，并发下帧可能乱序落盘
  （已修：序号分配移入 WriteAsync 写锁内，CreateEnvelope 留占位保 wire 字段序；
  RunJsonlWriterTests 并发回归锁定，64 路并发流程序号单调无空洞）
- artifact：父 delegate_batch 结果 + explorer 两次大 read_file 均落盘；SessionReference
  脚注可回查（父代理凭脚注正确回答子会话 Id 询问）

**待补**：
- run 级自动化集成测试（把实弹路径锁进 RunProtocolTests，防回归）
- SecurityPolicyHook deny 不被 allowAlways 绕过（既有语义，Agent 套已覆盖，run 级复核）

**后续项验收（chat 支持时）**：提示标题带子代理身份；Live 暂停/恢复；并行子代理提示串行化；
先补既有串行 + Live + SelectionPrompt 组合的实机回归。

## 10. 实施步骤与状态

**v1（run 侧闭环）**：
1. ✅ core 枚举 + CliConfig.SubagentApproval 读取侧（config 命令面元培手动加）
2. ✅ RunJsonlWriter source/invocationId + IpcPermissionHook.RequestAsync + IpcAskChannel 重载
3. ✅ ISubagentInteractionChannel + StdioSubagentChannel + SubagentPassthroughHook
4. ✅ CliHostTemplate 扩展 + AttachDelegationTools 签名 + RunApplication 时序重排
5. ✅ adapter：创建后 AddHook + ask_user handler 替换 + 降级 Warning
6. ✅ 实弹 PASS（D7 已定：不加 run.started 字段）；⬜ run 级自动化集成测试 + 提交（待指令）

**后续项（chat 侧，D5=b）**：
7. 既有串行 + Live 组合实机回归 → Live 暂停机制 + 提示锁 + TerminalSubagentChannel +
   ChatApplication 两处调用点（按 §6.2 清单）
8. 文档同步（底座 §5 状态、AGENTS.md）随各批落地

## 11. 决策点清单

| # | 决策 | 结论 | 备注 |
|---|---|---|---|
| D1 | 枚举落位 | **已定：core Subagents 包** | per-definition 字段未来在 core |
| D2 | 入口暴露 | **修订已定：CliConfig.subagent_approval 继承，无 run flag** | 内部控制策略非宿主协议；与 PermissionPolicy 的差异原则见 §2；config 命令面元培手动加 |
| D3 | source 格式 | **已定：`subagent:<definitionId>` + 独立 invocationId 字段** | 并行实例区分 |
| D4 | 子代理审批范围 | **已定：跟随父通道口径** | run 全工具；chat 后续六工具 |
| D5 | chat 支持 | **已定：b，v1 仅 run，chat 降级** | 嵌套冲突分析 §6；a 留后续 |
| D6 | AllowAlways | **已定：自然落子会话，不特判** | 复用基础设施（§8） |
| D7 | run.started | **已定：不加**（2026-11-16 元培） | config 继承后漏传陷阱消失，纯可观察性不值得协议面 |