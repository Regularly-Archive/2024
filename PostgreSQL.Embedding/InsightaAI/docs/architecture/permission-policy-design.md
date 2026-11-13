# 权限策略设计：Default / FullAccess

- 状态：**草案**
- 日期：2026-10-28
- **变更（2026-11-13，元培拍板）**：§4.4 全局配置（config.json `permission_policy`）**作废**——策略是「一次会话或任务」的显式决策，只经 `--permission-policy` 指定，省略即 Default；不入 config.json。理由：full_access 的风险自担语义要求每次可见的显式决策，常驻配置会让「开了就忘」的无人值守状态被掩盖。§4.5 解析链随之简化为 `--permission-policy > Default`。snake_case JSON 契约（default / full_access）保留，供 desktop IPC 帧与未来会话级持久化槽位使用。
- 范围：`InsightaAI.Agent.Cli`（AgentCreationOptions / AgentFactory / RunApplication / RunOptions / CliConfig）、`InsightaAI.Agent`（IToolHook 体系）、桌面对接契约
- 决策来源：2026-10-28 与元培讨论——权限交互方式（CLI/IPC）与权限策略（是否审批）是正交维度，不应混在同一枚举里

## 1. 背景

### 1.1 现状

Agent 的工具执行拦截由三层叠加：

| 层 | 组件 | 职责 | 始终生效 |
|---|---|---|---|
| 安全策略 | `SecurityPolicyHook` | 按 config `deny_list`（exact/glob/regex）拒绝危险命令 | ✅ `EvaluateWhenToolAlwaysAllowed = true`，不可被 allowAlways 短路 |
| 工具审批 | `ToolPermissionHook`（CLI 终端）/ `IpcPermissionHook`（desktop JSONL） | 对指定工具逐次审批：Allow / AllowAlways / Deny | ❌ 取决于运行模式 |
| 工具集裁剪 | `CreateHostToolRegistry()` vs `CreateDefaultRunToolRegistry()` | IPC 模式给完整工具集；None 模式给裁剪集 | 取决于运行模式 |

三种交互场景各有自己的审批和 ask 通道：

| 场景 | 审批 hook | AskUserTool | 渲染方式 |
|---|---|---|---|
| **CLI chat** | `ToolPermissionHook` | 终端直接渲染 | Spectre Console 交互 |
| **Desktop run (IPC)** | `IpcPermissionHook` | `IpcAskChannel` | JSONL → desktop UI → stdin |
| **Subagent / headless** | 无（简化处理） | 无（简化处理） | 无通道 |

CLI 和 Desktop 的功能能力是对等的，差异只在渲染机制。Subagent 的"无交互"是人为简化——IPC 模式下子进程天然能写 JSONL、读 stdin，技术上可以做审批和 ask，只是当前选择不做。

现有控制字段：

```csharp
// AgentCreationOptions.cs
public bool EnableInteractiveToolPermission { get; init; } = true;
// → true: AgentFactory 挂 ToolPermissionHook（终端提示）
// → false: 不挂（subagent / run 模式）

// RunOptions.cs
public enum RunPermissionMode { None, Ipc }
// → None: 裁剪工具集，无审批通道
// → Ipc: 完整工具集 + IpcPermissionHook（JSONL permission.request/response）
```

### 1.2 问题

`RunPermissionMode` 混合了两个正交概念：

- **渲染通道**（怎么问）：CLI 终端 / IPC JSONL / 无——由入口决定（`ChatApplication` vs `RunApplication`），不是可选的
- **权限策略**（要不要问）：逐次审批 / 跳过审批

Desktop 需要"完全访问权限"模式（等同于 Codex YOLO 或 Claude Code `bypassPermissions`）——不弹审批，但工具集完整。当前架构无法表达这个组合：`None` 虽然不审批，但工具集被裁剪了；`Ipc` 工具集完整，但必须走审批。

进一步分析：非 profile 的 run 只有 desktop 在用，始终应走 IPC 通道。`None` 作为 `RunPermissionMode` 的默认值是个陷阱——desktop 忘记传 `permission: "ipc"` 就静默退化到裁剪工具集且无 ask 能力。Subagent 的"无交互"本质是 FullAccess 策略 + 简化处理，不需要独立的通道模式来表达。

### 1.3 业界参考

| Agent | 权限模型 | 维度拆分 |
|---|---|---|
| **Codex CLI** | `sandbox_mode`（read-only / workspace-write / danger-full-access）× `approval_policy`（on-request / never） | 两轴正交，组合成预设（Auto / YOLO） |
| **Claude Code** | `--permission-mode`（default / acceptEdits / plan / bypassPermissions） | 单轴多档，bypassPermissions 跳过所有审批但保留 deny rules |

共同点：**跳过审批 ≠ 跳过安全策略**。即使 YOLO / bypassPermissions，deny rules 和危险命令拦截仍然生效。

## 2. 目标 / 非目标

**目标**

- 引入 `PermissionPolicy` 枚举（Default / FullAccess），与现有 `RunPermissionMode`（交互方式）正交。
- `FullAccess`：不挂任何审批 hook（`ToolPermissionHook` / `IpcPermissionHook`），工具集完整，`SecurityPolicyHook` 保留。
- `Default`：维持现有行为——按交互方式挂对应的审批 hook。
- ~~支持全局配置（config.json）、会话级覆盖、run 单次覆盖三层解析链~~（已作废，2026-11-13：策略不入 config.json，只经 `--permission-policy` 指定，省略即 Default——见头部变更记录与 §4.5）

**非目标**

- 不做沙箱执行器（Docker/容器隔离，独立大工程）。
- 不做参数级权限控制（如"允许 `read_file` 但禁止读 `~/.ssh`"——这属于 `deny_list` 的职责）。
- 不引入 Codex 的 `sandbox_mode`（文件系统写入隔离）——当前架构是"本地任意执行"模型，沙箱不兼容。
- 不改变 `SecurityPolicyHook` 的行为和位置——它是安全底线，不是审批机制。

## 3. 概念模型

两个正交维度：

```
渲染通道 (channel)：  CLI 终端  |  IPC JSONL  ——由入口决定，不是可选的
权限策略 (policy)：   Default 逐次审批  |  FullAccess 无人值守
```

渲染通道不是 agent 的选择，而是运行入口的固有属性：`ChatApplication` → CLI 终端，`RunApplication` → IPC JSONL。权限策略才是 agent/宿主可选的。

组合矩阵：

| 渲染通道 × 策略 | Default | FullAccess |
|---|---|---|
| **CLI**（chat） | `ToolPermissionHook` + `AskUserTool`（终端交互） | 不挂审批 hook，不注册 `AskUserTool`（或 no-op），agent 自主运行 |
| **IPC**（run） | `IpcPermissionHook` + `AskUserTool`（JSONL → desktop UI） | 不挂审批 hook，不注册 `AskUserTool`（或 no-op），agent 自主运行 |

FullAccess 是无人值守语义：不只是跳过权限审批，`AskUserTool` 也不可用——agent 不存在任何等待人类回答的阻塞点。如果 agent 仍尝试调用 ask_user，no-op 版本返回"无人值守，请自行决策"，agent 拿到明确信号后继续执行。

Subagent 目前强制 FullAccess（简化处理），通道本身是可用的——将来如需给 subagent 加审批，IPC 通道现成。

**关键不变量**：无论策略如何，`SecurityPolicyHook` 始终挂载且不可被 allowAllowed 短路（`EvaluateWhenToolAlwaysAllowed = true`）。

## 4. 数据模型

### 4.1 PermissionPolicy 枚举

```csharp
namespace InsightaAI.Agent.Cli.Run;

/// <summary>工具执行的权限策略，与交互方式（RunPermissionMode）正交。</summary>
public enum PermissionPolicy
{
    /// <summary>
    /// 逐次审批：按交互方式挂对应的审批 hook（CLI 终端提示 / IPC JSONL 协议）。
    /// 用户可 AllowAlways 跳过后续同类工具的审批。
    /// </summary>
    Default,

    /// <summary>
    /// 无人值守：不挂审批 hook，所有工具直接执行；不注册 AskUserTool（或注册 no-op 版本
    /// 返回"无人值守，请自行决策"），agent 不存在任何等待人类回答的阻塞点。
    /// SecurityPolicyHook（deny_list）仍然生效——它是安全底线而非审批机制。
    /// 等同于 Codex YOLO 或 Claude Code bypassPermissions。
    /// </summary>
    FullAccess
}
```

### 4.2 AgentCreationOptions

在现有 `EnableInteractiveToolPermission` 旁新增 `PermissionPolicy`：

```csharp
public sealed record AgentCreationOptions
{
    // ... 现有字段不变 ...

    /// <summary>
    /// Whether this Agent may request interactive confirmation for selected tools.
    /// Hosts must set this to false for statically preauthorized subagents.
    /// </summary>
    public bool EnableInteractiveToolPermission { get; init; } = true;

    /// <summary>
    /// 工具权限策略。FullAccess 时不挂审批 hook（ToolPermissionHook / IpcPermissionHook），
    /// 所有工具直接执行；SecurityPolicyHook 不受此字段影响，始终生效。
    /// 缺省 Default：按交互方式挂对应的审批 hook。
    /// </summary>
    public PermissionPolicy PermissionPolicy { get; init; } = PermissionPolicy.Default;
}
```

**与 `EnableInteractiveToolPermission` 的关系**：

- `EnableInteractiveToolPermission` 回答"有没有终端可以交互"——是能力声明，subagent/run 永远 false。
- `PermissionPolicy` 回答"要不要问"——是策略选择，由宿主/用户决定。
- AgentFactory 的判断逻辑：`if (EnableInteractiveToolPermission && PermissionPolicy == Default)` → 挂 `ToolPermissionHook`。

### 4.3 RunRequest

```csharp
public sealed record RunRequest
{
    // ... 现有字段不变 ...

    /// <summary>
    /// 工具权限策略。FullAccess 时不挂 IpcPermissionHook，工具直接执行。
    /// 缺省 Default：走 IPC 审批协议。
    /// </summary>
    public PermissionPolicy PermissionPolicy { get; init; } = PermissionPolicy.Default;
}
```

### 4.4 全局配置（config.json）

> **⚠️ 已作废（2026-11-13 元培拍板）**：策略是「一次会话或任务」的显式决策，只经 `--permission-policy` 指定，省略即 Default，**不入 config.json**。理由：full_access 的风险自担语义要求每次可见的显式决策，常驻配置会让「开了就忘」的无人值守状态被掩盖。以下设计仅存档，勿实现。

```json
{
  "permission_policy": "default"
}
```

```csharp
// CliConfig.cs
[JsonPropertyName("permission_policy")]
[JsonConverter(typeof(CamelCasePermissionPolicyConverter))]
public PermissionPolicy PermissionPolicy { get; set; } = PermissionPolicy.Default;
```

缺省 `default`，旧 config.json 无此字段时保持 Default 行为（零迁移）。

### 4.5 解析链

**已简化（2026-11-13）**，只两级：

```
run --permission-policy > Default
```

config.json 槽位作废（§4.4）；会话级持久化留 v2。snake_case JSON 契约（default / full_access）保留，供 desktop IPC 帧与未来会话级持久化槽位使用。

## 5. 落地设计

### 5.1 AgentFactory 改动

当前代码（`AgentFactory.cs:166-169`）：

```csharp
if (options.EnableInteractiveToolPermission)
{
    agent.AddHook(new ToolPermissionHook("bash", "write_file", "read_file", "edit_file", "web_fetch", "capture_screen"));
}
```

改造后：

```csharp
if (options.EnableInteractiveToolPermission && options.PermissionPolicy == PermissionPolicy.Default)
{
    agent.AddHook(new ToolPermissionHook("bash", "write_file", "read_file", "edit_file", "web_fetch", "capture_screen"));
}
```

`SecurityPolicyHook` 的挂载（`AgentFactory.cs:165`）不变——它无条件挂载。

### 5.2 AskUserTool 处理

FullAccess 模式下 `AskUserTool` 不应有阻塞行为。两种方案：

**方案 A（推荐）：注册 no-op AskUserTool**

```csharp
// FullAccess 时注册一个立即返回的 no-op，而非不注册。
// 原因：agent 的 system prompt 提到了 ask_user 工具，不注册会导致
// agent 尝试调用时走"工具不存在"的错误路径，体验粗糙。
// no-op 返回明确信号，agent 可据此自行决策继续执行。
if (options.PermissionPolicy == PermissionPolicy.FullAccess)
{
    toolRegistry.Register(new AskUserTool(_ => Task.FromResult(
        "无人值守环境，无法询问用户，请基于现有信息自行决策。")));
}
```

**方案 B：不注册**

不注册 `AskUserTool`，agent 调用时走工具不存在的错误路径。简单但 agent 可能反复重试。

选 A：no-op 返回的文本是 agent 可理解的自然语言信号，agent 不会卡住也不会报错，而是自行判断继续执行。

### 5.3 RunApplication 改动

当前 IPC 模式下 `AskUserTool` 的注册（`RunApplication.cs:121-125`）：

```csharp
if (request.Permission == RunPermissionMode.Ipc)
{
    ipcAsk = new IpcAskChannel(writer, IpcPermissionTimeout);
    toolRegistry.Register(new AskUserTool(ipcAsk.AskAsync));
}
```

改造后：

```csharp
if (request.Permission == RunPermissionMode.Ipc)
{
    if (request.PermissionPolicy == PermissionPolicy.Default)
    {
        ipcAsk = new IpcAskChannel(writer, IpcPermissionTimeout);
        toolRegistry.Register(new AskUserTool(ipcAsk.AskAsync));
    }
    else
    {
        // FullAccess：no-op AskUserTool，不阻塞
        toolRegistry.Register(new AskUserTool(_ => Task.FromResult(
            "无人值守环境，无法询问用户，请基于现有信息自行决策。")));
    }
}
```

审批 hook 挂载（`RunApplication.cs:205-208`）：

```csharp
// Default 时才挂 IpcPermissionHook；FullAccess 跳过
if (request.Permission == RunPermissionMode.Ipc && request.PermissionPolicy == PermissionPolicy.Default)
{
    ipcHook = new IpcPermissionHook(writer, IpcPermissionTimeout);
    agent.AddHook(ipcHook);
    // ... stdin reader ...
}
```

工具集选择不变：`Ipc` 模式始终用 `CreateHostToolRegistry()`（完整工具集），无论策略是 Default 还是 FullAccess。

`AgentCreationOptions` 构造（`RunApplication.cs:180-194`）增加 `PermissionPolicy` 字段：

```csharp
options = new AgentCreationOptions
{
    // ... 现有字段 ...
    EnableInteractiveToolPermission = false,
    PermissionPolicy = request.PermissionPolicy, // 透传
};
```

### 5.4 CLI 命令

**run 命令**：新增 `--permission-policy` 参数。

```
insighta run --permission-policy full-access "重构这个模块"
```

```csharp
// RunCommand.cs
[Option("permission-policy")]
public PermissionPolicy? PermissionPolicy { get; set; }
```

解析：`--permission-policy` > Default（两级；config.json 不参与，§4.5 已简化）。

**chat 命令**：同样新增 `--permission-policy`。

```
insighta chat --permission-policy full-access
```

### 5.5 Desktop IPC 协议

Desktop 启动 `insighta run` 时，按用户选择的权限策略传参：

```json
{
  "input": "...",
  "session_id": "...",
  "permission": "ipc",
  "permission_policy": "full_access"
}
```

Desktop UI 侧：
- 新建会话 / 会话设置中提供权限策略选择（默认 / 完全访问）。
- 选择"完全访问"时，一次性风险确认弹窗（参考 Codex YOLO 模式的警告 UX）。

### 5.6 FullAccess 模式下的 hook 执行流

```
工具调用请求
  → Agent.CheckToolPermissionAsync
    → _alwaysAllowedTools 为空（无审批 hook 返回过 AllowAlways）
    → 遍历 _toolHooks：
      → SecurityPolicyHook.OnBeforeExecutionAsync（EvaluateWhenToolAlwaysAllowed = true）
        → 命中 deny_list → DenyByPolicy（工具被拒绝）
        → 未命中 → Allow（继续）
    → 无更多 hook → Allow（工具执行）
```

与 Default 模式的对比：

| 步骤 | Default（IPC） | FullAccess |
|---|---|---|
| SecurityPolicyHook | ✅ 检查 deny_list | ✅ 检查 deny_list |
| 审批 hook | ✅ IpcPermissionHook → permission.request | ❌ 不挂载 |
| allowAlways 短路 | ✅ 可能（用户选了 allowAlways） | ❌ 无（不需要） |
| 工具集 | 完整（CreateHostToolRegistry） | 完整（CreateHostToolRegistry） |

## 6. 安全考量

### 6.1 SecurityPolicyHook 不受策略影响

`SecurityPolicyHook` 在 `AgentFactory.cs:165` 无条件挂载，不在 `if (EnableInteractiveToolPermission)` 块内。`EvaluateWhenToolAlwaysAllowed = true` 保证它即使被 allowAllowed 短路也会执行。FullAccess 模式下它是唯一的拦截层。

**建议**：FullAccess 模式下，如果 config.json 未配置任何 `deny_list` 条目，AgentFactory 应输出一条 Warning 日志（不阻断），提示用户"完全访问权限下未配置 deny_list，无安全防线"。

### 6.2 deny_list 推荐配置

FullAccess 模式下建议至少配置以下 deny rules（可内置为默认 deny_list）：

```json
{
  "security": {
    "deny_list": [
      { "pattern": "rm -rf /", "mode": "exact" },
      { "pattern": "rm -rf ~", "mode": "exact" },
      { "pattern": "format*", "mode": "glob" },
      { "pattern": "mkfs*", "mode": "glob" },
      { "pattern": "dd if=*of=/dev/*", "mode": "glob" },
      { "pattern": "shutdown*", "mode": "glob" }
    ]
  }
}
```

这与 `BashTool.IsDangerousCommand()` 的硬编码列表形成对偶——deny_list 是用户可配置的外层，硬编码是工具内部的内层。

### 6.3 审计

FullAccess 模式下，工具调用不产生 `permission.request` 事件。建议在 JSONL 事件流中仍记录 `tool.start` / `tool.end` 事件（已有），Desktop 可据此展示工具执行日志。如需审计审批决策，`permission.request` 事件仅在 Default 模式下产生。

### 6.4 会话持久化

FullAccess 模式下不产生 `allowAlways` 决策，`SessionToolPermissionStore` 不会被写入。会话从 FullAccess 切回 Default 时，持久化的 allowAlways 列表（如果有的话）仍然有效——这是合理的，因为 allowAlways 是用户在 Default 模式下显式授予的信任，不应因策略切换而丢失。

反向：会话从 Default 切到 FullAccess 时，已有的 allowAlways 列表不产生实际效果（因为审批 hook 不挂载），但也不需要清除——切回 Default 时仍可用。

## 7. 实现计划

### Phase 1（v1）：枚举 + 基本通路

| 改动 | 文件 | 估时 |
|---|---|---|
| 新增 `PermissionPolicy` 枚举 + JSON converter | `Run/RunOptions.cs` 或 `Agent/Hooks/` | 0.5h |
| `AgentCreationOptions` 加 `PermissionPolicy` 字段 | `Services/AgentCreationOptions.cs` | 0.5h |
| `AgentFactory` 审批 hook 挂载条件加策略判断 | `Services/AgentFactory.cs` | 0.5h |
| `AgentFactory` FullAccess 时注册 no-op AskUserTool | `Services/AgentFactory.cs` | 0.5h |
| `RunRequest` 加 `PermissionPolicy` 字段 | `Run/RunOptions.cs` | 0.5h |
| `RunApplication` IPC hook + AskUserTool 条件分支 + options 透传 | `Apps/Run/RunApplication.cs` | 1.5h |
| `CliConfig` 加 `permission_policy` 字段 | `Models/CliConfig.cs` | 0.5h |
| `RunCommand` 加 `--permission-policy` 参数 | `Commands/RunCommand.cs` | 1h |
| `ChatCommand` 加 `--permission-policy` 参数 | `Commands/ChatCommand.cs` | 1h |
| FullAccess + 空 deny_list 的 Warning 日志 | `Services/AgentFactory.cs` | 0.5h |
| 测试：两种策略 × 两种交互方式 | — | 2h |
| **合计** | | **~9h** |

### Phase 2（v2，暂不实现）

**会话级持久化**：
- `SessionRecord` 加 `permission_policy` 字段，resume 时恢复
- `insighta sessions update --permission-policy` 命令
- Desktop 会话设置 UI 中的策略切换

**RunPermissionMode 收束**（已实施，2026-11-13；决策细节以 [`run-channel-policy-convergence-design.md`](run-channel-policy-convergence-design.md) D1–D8 为准）：
- run 恒 Stdio 通道：工具集恒全量池；`PermissionPolicy` 控制审批 hook 与 ask_user 形态（Default 真 IPC ask + stdin reader / FullAccess no-op、无 reader）
- `RunPermissionMode` 枚举和 `RunRequest.Permission` 字段移除
- `CreateNonInteractiveRunToolRegistry()` 与裁剪名单整体删除（原计划的 `CreateDefaultRunToolRegistry` 名不准）
- Profile run 路径同样收束：无策略时归一化 FullAccess（隐含静态预授权），descriptor 声明的 ask_user 以 no-op 承接，显式 Default + profile 报错（D2/D6）
- Subagent 的"无交互"由 FullAccess 策略表达，不再需要独立通道模式

## 8. 关联文档

- [`security/agent-security-design.md`](../security/agent-security-design.md) — SecurityPolicyHook 与 deny_list 设计
- [`tools/tool-permission-persistence-design.md`](../tools/tool-permission-persistence-design.md) — allowAlways 会话级持久化
- [`architecture/percho-fork-design.md`](../architecture/percho-fork-design.md) — run 协议与 desktop 对接契约
- [`architecture/model-management-design.md`](../architecture/model-management-design.md) — 解析链设计范式（全局 > 会话 > run 覆盖）
- [`i18n/tool-permission-hook.md`](../i18n/tool-permission-hook.md) — ToolPermissionHook 国际化资源
