# run 模式委派装配交接（2026-11-12）

> 状态：**问题已定位，修复方案已确定，代码未改动**
> 触发场景：`insighta run` 主 Agent 调用 `delegate` 委派子代理
> 下次会话入口：本文档 §5「待决问题」→ 按 §4 方案落地 → §6 验收

## 1. 结论速览

`insighta run` **无法完成子代理委派**，根因是 run 路径把「已按非交互安全策略裁剪的主 Agent 工具集」当成了「委派 host 工具集」传给子代理适配器，子代理按自己的 descriptor 取工具时取不到，直接抛异常。

- 失败信息：`Delegation failed: Subagent definition 'explorer' requests tool 'web_fetch', but the CLI host has not registered it.`
- 影响面：**5 个子代理模板中 3 个必然失败**（explorer / researcher / reviewer），planner 可用，pi-coder 另有独立问题
- chat 路径**不受影响**（`AgentFactory` 装配的 registry 是全量的），本文件开头那一轮对话里 chat 侧委派全部成功

## 2. 已完成的验证工作（本次会话实际跑过的）

### 2.1 chat 侧委派链路 —— 全部通过

| 场景 | 结果 | 关键证据 |
|---|---|---|
| 单路 delegate → explorer | ✅ | 子会话 `sessions/963b4aafe2c6/messages.jsonl` |
| delegate_batch 3 路并行 → explorer | ✅ | 三个独立子会话 `d43aa59c7d3b` / `2fa0c45f3d25` / `a9b2f607d4ee`，互不干扰 |
| 多轮内容质量 | ✅ | 3 路分别返回 docs/architecture（17 篇 5 类）、docs/tools（6 篇 3 类）、tests/（6 项目 101 文件），并主动与 AGENTS.md 记录交叉核对 |

### 2.2 run 侧事件协议 —— 通过

跑了一次普通任务（读 VISION.md 并概括），184 行 JSONL：

```
[1]   run.started
[2]   agentUserPrompt        messageId=eb89223bf1d8
[3]   agentTurnStart
[4]     usage 估算 context=17475 15.66%
[5]     agentRoundStart round=1
[10]    usage 校准 context=22197 19.89%
[11]      agentToolStart   read_file
[12]      agentToolEnd     read_file artifact=64e32ba47f5f
[13]    agentRoundEnd   round=1
[14]    usage 估算 context=18414 16.50%
[15]    agentRoundStart round=2
[181]   usage 校准 context=23586 21.13%
[182]   agentRoundEnd   round=2
[183] agentTurnEnd
[184] run.completed   exitCode=0 rounds=2 durationMs=15030
```

事件类型分布：`agentLlmStream`×169、`agentContextUsageChanged`×4、`agentRoundStart/End`×2、`agentToolStart/End`×1、`agentUserPrompt`/`agentTurnStart`/`agentTurnEnd`×1。

结论：run 的 JSONL 协议、usage 双态帧（估算/校准）、artifact 落盘、round 结构全部正常。

### 2.3 run 侧委派 —— 分两步暴露问题

**第一次尝试**（`insighta run "请使用 delegate ..."`，131 行）：模型回复

> 我这轮会话里没有 `delegate` 工具——当前可用的只有 capture_screen / glob / grep / read_file / read_image / whereami

即 `delegate` 工具**未注册**（当时 `CreateHostToolRegistry` 的 `Exclude(DelegationToolNames.All)` 仍生效 / 或默认路径未调用 `RegisterDelegationTool`）。

**第二次尝试**（同日稍后，172 行）：`delegate` 已被调用（`agentToolStart delegate` / `agentToolEnd delegate`），但 `isError: true`：

```json
{
  "toolName": "delegate",
  "isError": true,
  "resultPreview": "Delegation failed: Subagent definition 'explorer' requests tool 'web_fetch', but the CLI host has not registered it."
}
```

说明工具注册问题已解决（有人改了代码），但工具集口径问题暴露出来。

### 2.4 模型层遗留 —— 已恢复

会话早期子代理报过两类错误，均由配置变更引起，当前已正常：

- `Provider 'anthropic' not registered`（Available providers 为空）
- `Provider 'openai-response' not registered`

根因：子代理模型解析走 `definition.Model ?? _template.Config.PrimaryModel`，默认模型切换后 provider 名与 adapter 注册名一度不匹配。元培调整默认模型（现为 `workbuddy/auto`）后恢复。

## 3. 根因分析

### 3.1 代码链路（已逐行核对）

```
RunApplication.ExecuteAsync
  └─ :125  var toolRegistry = request.Permission == Ipc
              ? CreateHostToolRegistry()          // IPC：全量
              : CreateDefaultRunToolRegistry();   // 默认：裁剪后
  └─ :204  RegisterDelegationTool(toolRegistry, options);
              └─ :740  var adapter = new CliInsightaSubagentAdapter(
                           _agentFactory, _storage, llmClientFactory, template);
                           // ↑ template.ToolRegistry == 上面的 toolRegistry（裁剪后）
                           // ↓ 子代理运行时改名取工具
              └─ CliInsightaSubagentAdapter.cs
                   var tool = _template.ToolRegistry.GetExecutor(toolName)
                       ?? throw new InvalidOperationException(
                              $"Subagent definition '{definition.Id}' requests tool '{toolName}', " +
                              $"but the CLI host has not registered it.");
```

### 3.2 两处关键代码

**`RunApplication.cs:39-46`** —— 非交互默认裁剪名单：

```csharp
private static readonly string[] NonInteractiveDefaultDeniedTools =
[
    "ask_user", /*.. DelegationToolNames.All,*/ "bash", "write_file", "edit_file", "web_fetch", "web_search",
    .. SkillToolNames,
    .. McpToolNames,
    .. MemoryToolNames,
    .. TodoToolNames
];
```

注意注释掉的 `DelegationToolNames.All` —— 有人已为「允许 run 委派」放开了委派工具本身，但**没有同步放开子代理需要的工具**。

**`RunApplication.cs:509-516`** —— 默认 run registry：

```csharp
private ToolRegistry CreateDefaultRunToolRegistry()
{
    var registry = new ToolRegistry();
    if (_config.EnableBuiltInTools)
        registry.AddBuiltInTools(parallelToolExecution: _config.ParallelToolExecution);

    return registry.Exclude(NonInteractiveDefaultDeniedTools);
}
```

`BuiltInToolsExtensions.AddBuiltInTools`（第 58-69 行）实际注册了 12 个工具，含 `web_fetch` / `web_search` / `bash` / `write_file` / `edit_file` / `todo_write` —— 全被上面这行 `Exclude` 裁掉。

### 3.3 矛盾点

| | 主 Agent（run 默认） | 子代理（静态预授权） |
|---|---|---|
| 能力来源 | `NonInteractiveDefaultDeniedTools` 负向裁剪 | descriptor `toolNames` 正向白名单 |
| 安全模型 | 非交互环境不敢给写/网络/bin | descriptor 显式声明即可授予 |
| 实际效果 | 收窄 | **被主 Agent 的收窄牵连** |

子代理的静态预授权设计（见 `docs/architecture/agent-invocation-design.md`）本意是「descriptor 声明什么就能用什么」，run 路径让这条契约失效。

### 3.4 影响面（当前 5 个模板实测）

```
explorer     tools=read_file,grep,glob,web_fetch           → ❌ 缺 web_fetch
researcher   tools=web_search,web_fetch,read_file,grep,glob → ❌ 缺 web_search, web_fetch
reviewer     tools=read_file,grep,glob,bash                 → ❌ 缺 bash
planner      tools=read_file,grep,glob                      → ✅ 可用
pi-coder     tools=(空)                                     → ⚠️ 见 §3.5
```

**3/5 模板在 run 模式下必然失败**，且失败发生在取工具阶段，不是模型能力问题。

### 3.5 pi-coder 独立问题（另一条线，本次未修）

```
pi subagent could not locate the pi CLI entry script.
Install @earendil-works/pi-coding-agent globally or set PiProcessOptions.PiCliScriptPath explicitly.
```

但 `npm ls -g` 显示 `@earendil-works/pi-coding-agent@1.1.0` **已全局安装**（`C:\nvm4w\nodejs\node_modules`），且 `Get-Command pi` 能在 `InsightaAI.Agent.Desktop\node_modules\.bin\` 下找到 `pi.CMD` / `pi.ps1`。

结论：`CliPiSubagentAdapter` 的入口脚本探测逻辑有缺陷，不是「没装」。待查。

## 4. 修复方案（方案 A，已与元培对齐方向，未落地）

### 4.1 核心思路

给委派链一份**不受非交互裁剪影响的完整 host 工具集**；主 Agent 自己的 registry 保持裁剪不动。

理由：子代理是**静态预授权**——descriptor 显式声明 `toolNames` 才授予，这与「主 Agent 在无人值守时不该拿到写/网络/bin」是两个正交的安全问题，不应共用同一份裁剪结果。

### 4.2 改动点（3 处，均在 `RunApplication.cs`）

**① 新增委派 host registry（`CreateHostToolRegistry` 旁）**

```csharp
// 委派基线：子代理是静态预授权（descriptor 显式声明 toolNames），
// 不应继承主 Agent 的非交互裁剪名单，否则 explorer/researcher/reviewer
// 这类声明了 web_fetch / web_search / bash 的模板会在取工具时直接抛异常。
private ToolRegistry CreateDelegationHostToolRegistry()
{
    var registry = new ToolRegistry();
    if (_config.EnableBuiltInTools)
        registry.AddBuiltInTools(parallelToolExecution: _config.ParallelToolExecution);

    return registry;
}
```

**② `RegisterDelegationTool` 增加 `hostTools` 参数并改用它**

```csharp
private void RegisterDelegationTool(
    ToolRegistry toolRegistry,
    AgentCreationOptions template,
    ToolRegistry hostTools)
{
    ...
    // 子代理取工具走完整 host 集，而不是主 Agent 的裁剪后 registry
    var delegationTemplate = template with { ToolRegistry = hostTools };
    var adapter = new CliInsightaSubagentAdapter(
        _agentFactory, _storage, llmClientFactory, delegationTemplate);
    ...
}
```

**③ 调用点（`:204`）传入**

```csharp
RegisterDelegationTool(toolRegistry, options, CreateDelegationHostToolRegistry());
```

### 4.3 边界与风险

- **主 Agent 权限不变**：run 默认模式仍然没有 `bash` / `write_file` / `edit_file` / `web_fetch` / `web_search` / `ask_user` / skills / mcp / memory / todo
- **子代理仍受约束**：`CliInsightaSubagentAdapter.CreateExcludedToolNames` 继续排除委派族工具（深度限 1）与 todo 工具；`AgentConfig.ExcludedToolNames` 仍生效
- **IPC 模式行为不变**：`CreateHostToolRegistry()` 本就是全量，`request.Permission == Ipc` 时两条路径结果一致
- ⚠️ **两份 registry 实例的副作用**：`AddBuiltInTools` 内部构造共享 `FileReadState`（`read_file` → `edit_file` 读缓存）。分离后子代理的 `edit_file` 读不到主 Agent 的 `read_file` 缓存 —— 但子代理本就运行在独立会话与独立上下文中，不共享缓存是更正确的语义，**判定为可接受**
- ⚠️ **需评估**：`_config.EnableBuiltInTools == false` 时委派 registry 为空，子代理会全部失败。是否要给出更明确的错误信息（而非逐个工具报缺失），待定

### 4.4 被否决的方案

- **方案 B（改 explorer 定义去掉 web_fetch）**：治标不治本，researcher / reviewer 同样会撞，且篡改用户数据文件

## 5. 待决问题（明天额度恢复后先讨论这几条）

1. **方案 A 是否直接落地**，还是先只做最小改动（仅在 `RegisterDelegationTool` 里临时构造全量 registry）？
2. **`web_fetch` / `web_search` 这类网络工具是否应无条件授予子代理**？run 是非交互无人值守场景，主 Agent 被禁止联网，子代理联网是否需要额外开关（如 `--allow-subagent-network`）？
3. **`bash` 授予 reviewer** 同理 —— reviewer 在 run 下能执行 shell，是否有安全面超出预期？
4. **`EnableBuiltInTools == false` 时的委派语义**：静默失败还是启动即报错？
5. **pi-coder 入口探测**：是否一并修（§3.5）？
6. **是否需要测试覆盖**：`RunProtocolTests` 补一条「run 默认模式委派 explorer 成功」的集成测试（当前 0 覆盖）

## 6. 验收清单（修复后执行）

```powershell
# 1. 默认模式委派（本次失败场景）
insighta run "请使用 delegate 工具把任务委派给 explorer，委派内容：一句话说明 src 下有几个项目。收到后原样转述。"

# 2. 批量委派
insighta run "用 delegate_batch 并行委派 explorer 和 planner 各完成一个只读调研任务。"

# 3. IPC 模式回归（不应受影响）
insighta run --permission-mode ipc "用 delegate 委派 explorer 列出 docs 目录"

# 4. 主 Agent 权限未放宽（应有 bash/write_file 被拒或工具不存在）
insighta run "用 bash 执行 Get-Date"

# 5. 测试
dotnet test
```

判定标准：
- 场景 1/2 出现 `agentToolStart delegate` + `agentToolEnd` 且 `isError: false`，输出含 `[subagent session: ...]`
- 场景 4 确认主 Agent 仍无 bash
- 全量测试通过（基线：Agent 478 / CLI 167）

## 7. 相关文件索引

| 文件 | 作用 |
|---|---|
| `src/InsightaAI.Agent.Cli/Apps/Run/RunApplication.cs` | 主战场：`:39` 裁剪名单、`:204` 委派注册、`:509` 默认 registry、`:518` host registry、`:739` `RegisterDelegationTool` |
| `src/InsightaAI.Agent.Cli/Services/CliInsightaSubagentAdapter.cs` | 子代理适配器，`CreateRestrictedToolRegistry` 抛异常处 |
| `src/InsightaAI.Agent/Extensions/BuiltInToolsExtensions.cs` | `AddBuiltInTools` 实际注册的 12 个工具 |
| `src/InsightaAI.Agent/Tools/DelegationToolNames.cs` | 委派族工具名单单一事实来源 |
| `docs/architecture/agent-invocation-design.md` | 子代理契约设计（静态预授权语义） |
| `~/.insighta/subagents/*/subagent.json` | 5 个模板定义（toolNames / model / maxToolRounds） |

## 8. 本次会话的其它产出

- 确认 chat 侧委派与并行委派工作正常（§2.1），子会话可经 `session replay` 回查
- 确认 `insighta run` 事件协议完整（§2.2），usage 双态帧、artifact、round 结构均正常
- 记录一条项目记忆（`4ced7923edeb`）：委派失败的初始现象与修复方向


## 9 
我在考虑，我们下一个目标是让子代理的审批/ask 这些事件透传到主 agent，但可以控制子代理要不要弹，默认是静默执行的，这样子如何？

todo_write, where_am_i 这类 agent 自己的工具，应该始终放行
其它的工具默认拦截
子代理可以拥有和父 agent 不同的权限
