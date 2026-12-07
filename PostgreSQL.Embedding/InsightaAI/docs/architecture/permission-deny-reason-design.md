# 权限拒绝原因枚举化设计（#34 S2-2）

- 状态：**提案（讨论中）**——方案方向经 pi-coder 交叉 review 确认成立；开放决策点见 §7，待元培拍板后实施
- 日期：2026-12-07
- 决策来源：2026-12-07 元培质疑驱动澄清（「DenyByHostLost 和 DenyByTimeout 都是取消了吧」）→ Insighta 与 pi-coder 两轮交叉 review 收口
- 范围：`InsightaAI.Agent`（IToolHook.cs / Agent.cs）、`InsightaAI.Agent.Cli`（IpcPermissionHook.cs）、Telemetry、测试
- 关联：TODO.md #34 S2-2、`subagent-approval-policy-design.md`（审批透传）、`permission-policy-design.md`（Default/FullAccess 策略层——本文档是决策**结果**归因层，正交）、`run-channel-policy-convergence-design.md`（#51 取消传播）

## 1. 问题

IPC 审批的三类 fail-closed（超时 / 宿主断连 / 宿主崩溃）在代码里全部坍缩为 `ToolHookResult.Deny`，最终被 `Agent.cs` 翻译为：

> "Tool execution denied by user. Use `ask_user` if need to understand reason."

**模型收到的拒绝理由本身是错的**——根本没有用户应答过，是宿主没响应。这不只是 Telemetry 归因缺失：拒绝文本会持久化进 messages.jsonl，resume 后模型真实读到它，错误归因会误导后续行为（模型以为用户拒绝过）。

## 2. 现状代码事实（2026-12-07 查证）

1. `src/InsightaAI.Agent/Hooks/IToolHook.cs:47-60`：`ToolHookResult` 四值枚举 Allow / AllowAlways / Deny / DenyByPolicy；`IToolHook.OnBeforeExecutionAsync` 返回该枚举。
2. `src/InsightaAI.Agent/Agent.cs:556-606` `CheckToolPermissionAsync`：遍历 `_toolHooks`；Allow/AllowAlways 继续，Deny/DenyByPolicy 短路返回；**`default: continue` 是 fail-open 缺省**。
3. `src/InsightaAI.Agent/Agent.cs:865-881` `ExecuteSingleToolAsync`：非 Allow/AllowAlways 时翻译为两段硬编码英文（DenyByPolicy → security policy；其余 → denied by user）。
4. `src/InsightaAI.Agent.Cli/Apps/Run/IpcPermissionHook.cs:97-106`：`Task.WhenAny(pending.Task, Task.Delay(_timeout, runToken))` 后一行 fallthrough `completed == pending.Task ? pending.Task.Result : ToolHookResult.Deny` 同时覆盖「纯超时」与「runToken 取消」（pi review N1 当时有意合并）。
5. `IpcPermissionHook.cs:162-175` `CancelAll`：宿主 EOF / stdin 断连 / 宿主崩溃三源共用，批量 `TrySetResult(Deny)`；另有第三调用源 `RunApplication.ExecuteAsync` finally（run 异常失败路径也调）。
6. 宿主主动 deny 走 `TryCompleteLine` → `pending.Task.Result = Deny`（:140-144）。
7. `ToolCallResponse(bool IsAllowed, ToolResult ToolResult)`（ToolCallExecutor.cs:300）已把结果坍缩为 bool——Telemetry 目前只有 allow/denied 二值。
8. chat 通道 `TerminalPermissionHook` 无超时（阻塞终端提示），不受本设计影响。

## 3. 方案选择记录（三条路对比）

| 路线 | 结论 | 理由 |
|---|---|---|
| **扩 ToolHookResult 枚举** | ✅ 采纳 | 全消费面仅 `Agent.cs:579` 一个 switch + `:873-879` 一个翻译点（pi 逐一核实，其余全是值透传或 bool 坍缩）；`DenyByPolicy` 已是枚举内细分拒绝的先例，加值同构；additive 不触 `IToolHook` 签名 |
| 结构化 payload（改 IToolHook 契约） | ❌ | 破坏五个 hook 实现 + 全部测试 stub；成本与收益不成比例 |
| Metadata/Details 侧信道 | ❌ 单独走不通 | 解决不了核心问题——`CheckToolPermissionAsync` 返回值仍坍缩为 Deny，翻译点写不出正确文本；context 传值是隐式状态（bug 温床）。**作为消费载体保留**（见 §6） |

## 4. 核心澄清（2026-12-07 元培质疑的处置）

元培：「DenyByHostLost 和 DenyByTimeout 都是取消了吧」——**对**。两者与 `Deny` 在决策效果上完全相同（工具不执行），机制上都是「未获应答的保守取消」。**新枚举值不改变任何权限行为，承载的纯粹是事后归因**（为什么没执行成）：文本措辞 + Telemetry label。因此衍生出两个方案：

### 方案 A：二分（Insighta 倾向，推荐）

- `DenyByTimeout` = 宿主**活着但卡住**（desktop 端 bug）；`DenyByHostLost` = 通道**死了**（进程/管道没了）
- 分类是确定性的（`delayTask.IsCanceled` 终态判定，无模糊地带，见 §5）
- 价值：Telemetry 上「宿主慢」vs「宿主死」是两类不同 bug，排查方向完全不同（#51 stdout 管道挂死的实弹经验）；文本细分价值较弱（两场景给模型的指引趋同：都禁止重试）
- 成本：一个 `IsCanceled` 判断 + 一行分支 + 两个枚举值

### 方案 B：合并为一个 `DenyByUnanswered`

- 「未获应答，fail-closed」通吃，fallthrough 无需拆分支，枚举更小
- 代价：Telemetry 归因混桶，宿主卡死与宿主死亡在 dashboard 上不可分

**未拍板**：A / B 选择待元培定。以下正文按方案 A 书写；若选 B，§5 的映射表收敛为单值，其余不变。

## 5. 最终设计（按方案 A）

### 5.1 枚举扩展

```
ToolHookResult:
  Allow / AllowAlways / Deny / DenyByPolicy   ← 现有四值不动
  + DenyByTimeout    （审批方时限内未应答）
  + DenyByHostLost   （审批通道不可用：EOF / 断连 / 崩溃 / run 取消）
```

**不加 `DenyByCancelled`**（pi 论证，采纳）：CancelAll 的三个调用源（stdin reader EOF/异常、reader finally 的 OCE、ExecuteAsync finally）与 `TryCancel` 并发发生、到达顺序不定，钩子在分类时刻无法可靠区分「用户主动停」与「宿主死了」——加第三个值会制造同一事件在两值间的**非确定归类**，比诚实的合并桶更糟。可分类性是加值的门槛，不是语义偏好的问题。

### 5.2 fail-closed 映射（行为变更对照）

| 场景（代码位置） | 现在 | 之后 |
|---|---|---|
| IPC 审批超时（IpcPermissionHook.cs:105 fallthrough，delay 任务 RanToCompletion） | Deny | `DenyByTimeout` |
| run 取消（同 fallthrough，delay 任务 Canceled） | Deny | `DenyByHostLost` |
| CancelAll：EOF / 断连 / 崩溃 / run 异常失败（:173 + RunApplication finally） | Deny | `DenyByHostLost` |
| 宿主主动 deny（:140-144 应答路径） | Deny | **不变**（真·用户拒绝） |
| **未知枚举值（Agent.cs:600 default 分支）** | **continue（放行）** | **fail-closed（拒绝）** ← M1 |

**M1（pi 抓出，Insighta 与 pi 一致同意同批修，待元培确认）**：`default: continue` 意味着未来加值忘写分支就静默放行——fail-open 缺省。本次扩枚举恰是踩雷操作。修法：default 分支改为 fail-closed（按 DenyByPolicy 语义拒绝），翻译点 `_` 臂给中性 fail-closed 文本。行为语义变更：未知值放行 → 拒绝；枚举封闭，现实无未知值，本次零行为差异，方向性归正。

### 5.3 分类机制（pi m2 修正）

fallthrough 拆分支用 **delay 任务终态**分类，不用 `runToken.IsCancellationRequested`：

```csharp
var delayTask = Task.Delay(_timeout, runToken);
var completed = await Task.WhenAny(pending.Task, delayTask).ConfigureAwait(false);
// ...
if (completed == pending.Task)
{
    return pending.Task.Result;   // 宿主应答最高优先（TrySet 先到先得，语义不变）
}
return delayTask.IsCanceled ? ToolHookResult.DenyByHostLost : ToolHookResult.DenyByTimeout;
```

理由：flag 检查存在窄误归因窗口（timer 先到点、WhenAny 返回之后、读 flag 之前 token 恰好取消 → 真超时被归 HostLost）；任务终态判定零成本消掉该窗口，且天然覆盖 `runToken = CancellationToken.None` 缺省场景。CancelAll 路径不走 fallthrough——`TrySetResult(DenyByHostLost)` 直接完成 pending.Task，`completed == pending.Task` 取值。

### 5.4 翻译文本（Agent.cs:875-877，四分支 + 兜底）

| 值 | 文本要点 |
|---|---|
| `Deny` | 原句不变（含 ask_user 引导——只有真·用户拒绝时引导才合理；pi 三段论：策略拒绝不可协商不引导，fail-closed 引导 = 让模型再挂满超时，真拒绝引导 = 问清楚是合理下一步） |
| `DenyByPolicy` | 原句不变 |
| `DenyByTimeout` | 中性 fail-closed 措辞 + **祈使句禁止重试**（pi n1：措辞落实到「禁止」级别，否则模型会再等满超时） |
| `DenyByHostLost` | *"The approval channel is no longer available; the call was denied (fail-closed)."* ——刻意不断言宿主已死：run 异常失败路径的 CancelAll 此时宿主可能活着（pi m3 已知误归因，记档接受，不为它加值） |
| `_` 兜底 | 通用 fail-closed 文本（配合 M1 双保险——扩值忘写翻译分支时不复发「denied by user」错误归因） |

已知误归因记档：ExecuteAsync finally 的 CancelAll 在「LLM 端点挂了导致 run failed、宿主还活着」场景把 DenyByHostLost 用在仍有应答能力的通道上——频率低、影响仅 Telemetry 噪声，不为它增加分类复杂度。

### 5.5 消费载体（pi M2 补缺口）

`ToolCallResponse` 把结果坍缩为 bool，Telemetry 拿不到 reason——载体现成，分工明确：

- **`ToolResult.Metadata["permission.denyReason"]`** → Telemetry：`ToolCallHandlerTelemetryWrapper` 已有 `foreach meta → SetTag` 循环（ToolCallHandlerTelemetryWrapper.cs:62-66），span tag 免费获得；label 取值 deny / policy / timeout / host_lost（低基数）
- **`ToolResult.Details`** → desktop 结构化渲染（既定分工：Details 给 UI / Metadata 给遥测；Details 硬约束「不进模型上下文」，deny reason 是框架事实，合规）
- **`IpcAskChannel.UnansweredNote` 不枚举化**（pi n2 记档）：ask 返回 string 供模型阅读、无归因需求，与新枚举值的不对称是设计使然
- 新翻译文本保持 Agent.cs 内联（单行无 #53 CRLF 风险，pi n3；若未来加长参照 stop-nudge 先例迁 PromptTemplate）

## 6. 测试计划

| 项 | 内容 |
|---|---|
| RunIpcPermissionTests | 既有 5 项断言更新：timeout 1 + CancelAll 3 + token-cancel 1 |
| RunSubagentApprovalTests | **要改 2 处**：`Channel_Should_Fail_Closed_On_CancelAll`（:122 → DenyByHostLost）、`Channel_Approval_Should_Deny_On_Timeout`（:136 → DenyByTimeout）；**不许动 2 处**：:165 / :221 是宿主真实 deny，必须保持 `ToolHookResult.Deny`（两组分开列，防机械替换冲掉正确断言，pi m1） |
| 翻译文本 | 四分支 + `_` 兜底各自的文本断言；Deny / DenyByPolicy 原文回归不变 |
| default 分支 | M1：未知值（测试用不存在的枚举强转）→ 拒绝且文本为通用 fail-closed |
| 类头 remarks | IpcPermissionHook.cs 头部 "default to ToolHookResult.Deny via CancelAll" 同步更新 |
| 全量回归 | 现有测试套全绿 + lint |

## 7. 开放决策点（待元培拍板）

1. **方案 A（二分）vs 方案 B（合并 DenyByUnanswered）**——Insighta 推荐 A，理由见 §4；选 B 则 §5.1/5.2 收敛为单值，成本再降一点。
2. **M1 fail-open 归正**——Insighta 与 pi 一致同意同批修（本次零行为差异、拆未来静默放行的雷）；属方向性语义变更，需元培知情确认。

## 8. 验收标准

1. 全部测试绿 + lint 过。
2. **resume 投影实证（pi m4，核心卖点验证）**：实弹 run 中途取消 → resume 同会话 → 断言模型可见的拒绝文本为 HostLost 措辞而非 "denied by user"。拒绝消息持久化在 messages.jsonl，resume 后模型真实读到——这是「文本正确」的最直接验证路径。
3. Telemetry：实弹一次超时 + 一次 CancelAll，dashboard / span 上 denyReason label 正确区分。
4. chat 通道零回归（TerminalPermissionHook 无超时，路径不变）。

预计工作量：1-1.5 天（含测试与实弹）。
