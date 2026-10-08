# 会话级工具权限持久化设计

> 状态：已实现（commit `d71205c`，2026-10-08）
> 关联：`architecture/percho-fork-design.md`（run 协议）、`docs/TODO.md` #26（后续演进）

## 1. 背景与问题

### 1.1 现状机制

Agent 的工具审批链路中，hook 可以返回三种决策：`Allow`（放行本次）、`Deny`（拒绝）、`AllowAlways`（本次放行，且**以后同类工具不再询问**）。

"以后不再询问"的实现是 `Agent` 实例上的一个字段：

```csharp
private readonly HashSet<string> _alwaysAllowedTools = [];
```

`Agent.CheckToolPermissionAsync()` 在 hook 循环开始前先查这个集合：命中则直接短路，所有审批 hook（除 `SecurityPolicyHook`）都不再被调用；hook 返回 `AllowAlways` 时工具名加入集合。

关键事实：**这个集合的生命周期 = Agent 实例的生命周期**。

### 1.2 生命周期错配

| 模式 | Agent 生命周期 | AllowAlways 实际语义 |
|------|--------------|---------------------|
| chat CLI | 整个会话一个 Agent | ✅ 随会话存活，符合用户预期 |
| run（None / profile） | 静态预授权，不走审批 hook | 不涉及 |
| run（IPC） | 随进程生灭 | ❌ 只在本进程内兑现 |

run 模式下每次 `insighta run` 都是独立进程：宿主第一次对 bash 回了 `allowAlways`，下一个 run 同名工具照样弹 `permission.request`。协议注释承诺的 "always" 在跨进程维度落空。

chat 模式有同样的问题只是不容易察觉：会话退出后 resume，之前 `allowAlways` 过的工具又要重新确认。

对 Percho fork 桌面工作台（run 协议的主要宿主）来说，这意味着宿主要么每个任务重复弹审批（体验差），要么自己在宿主侧模拟"记住授权"——而协议本身没有承载这个状态。

## 2. 方案调研

调研了四个方向：

### 方案 A：宿主侧记忆（协议不变）

宿主收到 `allowAlways` 后自己记住工具名，后续 run 收到同名 `permission.request` 自动回 allow。

- ✅ CLI 零改动，今天就能做
- ❌ 每次 run 仍有一轮 request/response 往返（本机管道可忽略，但语义上仍是"问了再自动答"）
- ❌ 授权状态散落在各宿主实现里，每个宿主都要重做一遍

### 方案 B：CLI 全局磁盘持久化（否决）

CLI 把 allowAlways 决策写到全局文件（如 `~/.insighta/permissions.json`），进程启动时加载。

- ❌ 授权证据落在子进程手里：恶意进程可改文件给自己预授权
- ❌ 作用域边界模糊（全局？项目？会话？），审计与过期机制都要从头设计
- ❌ 宿主未必希望子进程自行持久化授权状态

### 方案 C：协议级预授权（暂缓）

`RunRequest` 增加 `PreApprovedTools`（CLI `--allow-tool <name>` 可重复），宿主启动 run 时显式传入预授权列表。

- ✅ 跨进程 allowAlways 语义由协议显式承载，授权状态留在宿主，CLI 保持无状态
- ✅ 与 `RunRequest.AllowedToolNames`（profile 收窄，只能减工具）形成对偶
- ❌ run 专属，chat resume 的同类问题没有覆盖
- 结论：记入 TODO #26，作为宿主自主持久化授权时的补充通道

### 方案 D：会话目录持久化（采纳）

AllowAlways 决策持久化到**会话目录**（`~/.insighta/sessions/{id}/permissions.json`），Agent 创建时按 sessionId 预填。

- ✅ 与现有会话模型契合：session 目录已经是 messages.jsonl、memories/、tool_results/ 的家，权限状态归位同一处
- ✅ **chat resume 同样受益**——这是 C 做不到的
- ✅ 作用域天然限死在会话内，不产生全局授权泄露面
- ✅ 宿主集成路径现成：首跑从 `run.started` 取 sessionId，续跑 `--session <id>` 带上即可继承授权

选型理由：D 是唯一同时覆盖 chat 与 run、且不需要引入新授权作用域的方案。C 与 D 不冲突，共享同一个注入点（见 §3.3），未来按宿主需要补充。

### 命名决策

接口命名为 `IToolPermissionStore` 而非 `IAllowListStore`：前者表达"工具权限状态的持久化存储"这一角色，未来 deny 决策、参数级规则都能进来；方法名则按具体状态命名（`LoadAlwaysAllowedToolsAsync` / `PersistAlwaysAllowedToolsAsync`），避免接口退化成万能袋子。

## 3. 落地设计

### 3.1 接口契约

```csharp
namespace InsightaAI.Agent.Security;

public interface IToolPermissionStore
{
    Task<IReadOnlyList<string>> LoadAlwaysAllowedToolsAsync(
        string sessionId, CancellationToken cancellationToken = default);

    Task PersistAlwaysAllowedToolsAsync(
        string sessionId, IReadOnlyList<string> toolNames,
        CancellationToken cancellationToken = default);
}
```

Agent 经私有容器 `GetService<IToolPermissionStore>()` 解析——**未注册时行为与旧版完全一致**，Agent 核心不感知持久化是否存在。接口放 `InsightaAI.Agent`，实现放 CLI 层，与其他基础设施（Memory、Storage）的分层一致。

### 3.2 写点：首个 AllowAlways 触发

```csharp
case ToolHookResult.AllowAlways:
    bool added;
    lock (_alwaysAllowedGate)
    {
        added = _alwaysAllowedTools.Add(toolName);
    }
    if (added)
    {
        await PersistAlwaysAllowedToolsAsync(context);
    }
    alwaysAllowed = true;
    continue;
```

设计要点：

- **`HashSet.Add` 返回值触发**：只有真正新增才写盘。集合命中后同名工具直接短路不再进 hook，天然去重。
- **gate 锁**：`ParallelToolExecution` 默认开启，多个工具并发通过 `CheckToolPermissionAsync`，而 `HashSet` 非线程安全——并发 `Add` 是本方案调研时发现的**既有隐患**，本次一并修复（读、Add、快照统一走锁）。
- **快照后异步写**：持久化的是锁内 `ToArray()` 的快照，写盘期间不持锁。
- **best-effort 语义**：持久化失败只记 Warning 日志，权限决策不受影响（工具已经获准执行，不该因旁路存储失败而中断）；持久化期间的取消同样被吞——权限已授予，中断权在工具执行本身。

### 3.3 预填：Seed 与装配顺序

```csharp
// Agent
public void SeedAlwaysAllowedTools(IEnumerable<string> toolNames)
```

- 只增不清空、不触发回写（数据本身来自存储）。
- `AgentFactory.CreateAsync` 在 `options.SessionId` 非空时创建 `SessionToolPermissionStore`、经 `ConfigureServices` 注册、`Build()` 后 Load 并 Seed。

顺序保证：Seed 发生在 `CreateAsync` 内部，必然先于 `RunStreamAsync` 的首个工具调用；run IPC 的 `IpcPermissionHook` 由 `RunApplication` 在 `CreateAsync` 返回后才挂载，同样晚于 Seed。因此**首个工具调用即可短路**，恢复后的会话一个审批请求都不会发。

### 3.4 文件实现

`SessionToolPermissionStore`（CLI 层）：

- 路径：`~/.insighta/sessions/{sessionId}/permissions.json`，与 memories/、tool_results/ 并列，遵循会话目录布局约定
- 格式：

```json
{
  "version": 1,
  "alwaysAllowed": ["bash", "web_fetch"],
  "updatedAt": "2026-10-08T06:30:00.0000000Z"
}
```

- 写入：排序 + 去重（Ordinal）→ 临时文件 → `File.Move(overwrite: true)` 原子替换，进程中断不会留下半截 JSON
- 读取：文件缺失 → 空列表；**JSON 损坏 → 空列表**——损坏视作未授权，宁可重新询问，绝不静默放大授权
- 并发：同会话两进程同时写时最后写者获胜（与 messages.jsonl 的并发语义一致）

### 3.5 安全边界

| 防线 | 说明 |
|------|------|
| `SecurityPolicyHook` | `EvaluateWhenToolAlwaysAllowed=true`，deny 规则**每次工具调用都评估**，AllowAlways（含从文件 Seed 的）绕不过——不可绕过语义有测试锁定 |
| `ExcludedToolNames` | registry 层收窄，Seed 的列表突破不了——没注册的工具根本不可调用 |
| 作用域限死 | 授权文件在会话目录内，删除会话即删除授权；跨会话零泄露 |
| 损坏降级 | 坏文件 → 空授权 → 回到逐次审批 |

## 4. 语义边界

- **粒度 = 工具名级**。bash 的 allowAlways 等于该会话内所有 bash 命令免审（deny list 兜底）。参数级授权（"只放行 `dotnet build`"）明确排除在本次外，见 TODO #26。
- **作用域 = 会话级**。授权跟着 sessionId 走：宿主必须复用 sessionId 才能继承授权。每个任务开新 session 的宿主等于每次重新授权——这是宿主侧的使用约定。
- **`--session` 只 resume 不创建**。首跑不带 `--session`，从 `run.started` 事件取系统生成的 sessionId；续跑带上传入。这也正好匹配宿主"项目级会话"的组织方式。

## 5. 验证

### 5.1 单元测试（新增 8 项，全量 420 通过）

Agent 层（`ToolPermissionStoreTests`）：

- AllowAlways → store 收到 `(sessionId, [toolName])`
- Seed 后审批 hook 零询问、工具正常执行
- 未注册 store 时行为与旧版一致（回归）
- Seed 忽略空白名

CLI 层（`SessionToolPermissionStoreTests`）：

- Persist → Load round-trip（排序 + 去重）
- 缺失文件 → 空
- 损坏 JSON → 空
- 覆盖写 + 无残留 .tmp

### 5.2 实弹验证（真实 LLM，`tools/verify-permission-persist.ps1`）

```
run1: exit=0 permissionRequests=1 sessionId=9a14aaa1b74e
  permissions.json: alwaysAllowed=[bash]          [PASS]
run2: exit=0 permissionRequests=0 sessionId=9a14aaa1b74e
  resumed run skips permission.request            [PASS]
  bash actually executed in run2                  [PASS]
RESULT: ALL PASS
```

run1（新会话）发出 1 次审批请求，宿主回 `allowAlways` 后 `permissions.json` 立即落盘；run2 resume 同会话，**0 次审批请求**，bash 被 Seed 短路直接执行。

## 6. 后续演进

见 `docs/TODO.md` #26：参数级授权、协议级 `PreApprovedTools`、跨会话作用域。宿主侧"自动应答"（方案 A）仍可作为宿主不依赖会话复用时的兜底手段。
