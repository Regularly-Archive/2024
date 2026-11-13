# run 通道 × 策略收束设计（Step 3）

> 状态：**已实施**（2026-11-13 定稿并落地；desktop 侧 `--permission-mode` 移除与 `--permission-policy` 接线待同批发布）
> 上游：`cli-runtime-foundation-design.md` §2（两轴模型）、§6 Step 3；`permission-policy-design.md` §Phase 2
> 本文只写 Step 3 的收束决策与实施细节，两轴模型不重复展开。

## 1. 背景：一个被误读的过渡态

`RunPermissionMode`（`None` / `Ipc`）今天同时承载三件事，远超「通道」语义：

| 组合 | 工具集 | ask_user | 审批钩子 | stdin |
|---|---|---|---|---|
| `None` | 受限（裁 16 个） | 不存在 | 无 | 可传 task |
| `Ipc` + `Default` | 全量 host 池 | 真 IPC ask | `IpcPermissionHook` | 留给审批应答 |
| `Ipc` + `FullAccess` | 全量 host 池 | no-op ask | 无 | 不读 |

依据：`RunApplication.cs:120-122`（工具集）、`:123-136`（ask_user）、`:227`（钩子 + stdin reader）。

根因是把「没有通道」和「裁掉工具」焊成了一个枚举值。`CliAgentRuntime.cs:70-74` 的注释自己就承认这是过渡态：

> Main-agent projection for the run non-interactive transitional mode (pre-Phase-2) …
> Phase 2 removes this path along with RunPermissionMode.

而底座文档 §2 早已定调「通道是**入口固有属性，不可选**」，§2.1 的裁剪列也明确标注「run 过渡态」。**Step 3 就是兑现这两条既有约定**，不是新设计。

### 1.1 一次被否决的提议（记录以免重犯）

讨论中曾提议：新增 `PermissionPolicy.Restricted` 第三档，承接 `None` 的裁剪语义，让 run 默认落该档以保持裸 run 行为不变。

**已否决**（元培 2026-11-13）。理由：

- 它把「工具可用性」混进了「授权档位」，违背 §2 两轴正交
- 工具可用性本就归 profile / capability（Step 2b 的 `AgentCapabilityOptions` + `ExcludedToolNames` 已建好）
- 「默认策略不就是需要授权弹窗的吗」——Default 的语义就是逐次审批，不该被一个裁剪档稀释

**教训**：过渡期的捆绑包不是新档位。把它拆回各自的轴即可，不要为承接错位而新增概念。

## 2. 收束后的模型

```
通道 channel：入口固有属性，不可选，只承担消息传递（事件出 / 应答入），供下游消费
              chat = Terminal | run = Stdio | 未来 serve = WebSocket / HTTP
策略 policy： Default 逐次审批 | FullAccess 无人值守 —— 宿主/用户可选
工具可用性：  profile / capability 决定，与上述两轴无关
```

通道可替换而策略不变，是本次收束的核心收益：将来换 ws/http 只动传输层，审批语义与工具集不受影响。

**profile run = Stdio + FullAccess**（元培 2026-11-13 澄清）。通道照样存在（用于输出事件流），只是 policy 为 FullAccess 故没有审批往返。这与「profiles are pre-authorized」完全一致。

run 侧矩阵：

| | Default | FullAccess |
|---|---|---|
| 普通 run | 全量池 + IPC ask + `IpcPermissionHook` + stdin reader | 全量池 + no-op ask，无钩子，不读 stdin |
| profile run | **冲突，报错** | 全量池按 descriptor 白名单投影 + no-op ask |

不变量沿用底座 §2：`SecurityPolicyHook` 任何组合无条件挂载、不可被 allowAlways 短路；FullAccess ≠ 裁剪。

## 3. 决策清单

### D1 · 删除 `RunPermissionMode`，无替代品

通道由命令天性决定，不需要 flag。删除 `RunOptions.cs` 的枚举与 `RunRequest.Permission`、`RunCommand.cs:95/178-183` 的 `--permission-mode` 选项与解析。

`RunApplication` 内所有 `request.Permission == RunPermissionMode.Ipc` 判断改为无条件成立（run 恒 Stdio），审批相关判断改看 policy。

### D2 · profile 互斥条件改为 `Default && profile`（阻塞项）

现状 `RunApplication.cs:634-636`：

```csharp
if (request.Permission == RunPermissionMode.Ipc && !string.IsNullOrWhiteSpace(request.ProfileId))
    throw new InvalidOperationException(
        "IPC permission mode cannot be combined with --profile: profiles are pre-authorized.");
```

今天 `run --profile x` **只能配 `None` 用**。run 恒 Stdio 后这条会拒绝**所有** profile run——必须改。

新规则：profile 隐含 FullAccess（静态预授权），故只有显式 `--permission-policy default --profile x` 才冲突。错误文案改为指向策略而非通道。

> 这同时修正底座文档 §5.1:204 与 §6 Step 3:237 的「profile 路径保持互斥现状」——该表述在通道枚举消失后已不成立。

### D3 · 删除裁剪名单与受限 registry

删除 `CliAgentRuntime.cs:69-80` 的 `CreateNonInteractiveRunToolRegistry()` 与 `:94-100` 的 `NonInteractiveDeniedTools`（16 个：ask_user、bash、write_file、edit_file、web_fetch、web_search + skill 2 + mcp 3 + memory 5）。

run 一律取 `CreateHostToolPool()`。工具收窄改由 profile / capability 表达。

顺带收益：底座 §2.1:74 提到的「非 IPC 模式无 todo 实时事件」问题彻底消解——run 不再有非 IPC 形态。

`NonInteractiveDeniedTools` 是 `public static`，测试可能引用，需同步处理（见 §7）。

### D4 · 无宿主时快速失败

裸 `insighta run "task"` 的行为从「受限 + 无审批 + 跑完」变为「Default + 要问」。若 stdin 没有宿主，现行为是阻塞 10 分钟再 fail-closed Deny。

改为：policy 为 Default 且 `!Console.IsInputRedirected` → **启动即报错退出**，提示改用 `--permission-policy full-access` 或 `--profile`。

这不是通道猜测（通道恒为 Stdio），只是检测「无宿主接入」并早失败。无人值守脚本的迁移路径天然存在：FullAccess 不读 stdin、无等待点。

### D5 · stdin 与 task 来源：换键，不删除

**修订记录**：初版主张「task 恒走参数、删除 stdin-task 分支」，理由是「stdin 语义随策略漂移」。该理由已被推翻（元培 2026-11-13 质询后核实）。

关键事实：`RunApplication.cs:227` 的 stdin reader **只在 Default 时启动**；FullAccess 既不挂审批钩子、ask_user 又是 no-op，**协议从头到尾不读 stdin 一个字节**。所以不存在语义漂移——真实规则是「谁消费 stdin，谁占用它」。「通道恒在」指逻辑上随时可用，不等于物理上一直被读。

正确改法是把现有规则的键从 mode 换到 policy：

| 今天 | 改后 |
|---|---|
| `Ipc` → task 必须走参数 | `Default` → task 必须走参数或 `--task-file` |
| `None` → 允许 stdin 传 task | `FullAccess` → 允许 stdin 传 task |

保留 `RunCommand.cs:125-132` 的 `ReadToEndAsync()` 分支与显式 UTF-8 解码（Windows 中文系统 CP936 会把管道字节解成乱码，是修过的坑），`using System.Text` 保留。`:19` argument 描述改为说明「full-access 下可管道输入」。

收益：改动更小、不破坏 `echo "task" | insighta run --permission-policy full-access` 的 Unix 习惯、§6 少一条破坏性变更。

### D6 · ask_user 两档两形态

- Default → 真 IPC ask（`IpcAskChannel` + `AskUserTool`）
- FullAccess → `CreateNoOpAskUser()`（`CliAgentRuntime.cs:102-111`）

`None` 档「ask_user 干脆不存在」的形态消失，这是改进：no-op 给 LLM 明确的「自行决定」信号，优于工具缺失。

**已知坑**：`ToolRegistry.Exclude()` 对后续 `Register()` 同样生效。注册 IPC `AskUserTool` 前必须确保它不在排除名单里（D3 删名单后此坑自然消失，但 profile 投影路径仍需注意）。

### D7 · permissions.json 跨档位继承

宿主每次 spawn 传 policy，故同一会话不同 run 档位可能不同。会话级 AllowAlways 只在有审批钩子时有意义。

**决策**：`Default → FullAccess → Default` 后，之前授予的 AllowAlways **仍生效**。用户已表达过的授权不因档位切换被抹掉；`SecurityPolicyHook` 的 deny 仍每次评估、不可绕过。

FullAccess 期间不写不读该文件（无钩子）。

### D8 · 修正滞后的注释与文档

三方不一致已核实：

| 位置 | 内容 | 判定 |
|---|---|---|
| `CliConfig.cs:379` | 「权限策略刻意不入 config」 | ✅ 正确 |
| `PermissionPolicy.cs:8-9` | 「deliberately not a config.json key」 | ✅ 正确 |
| `RunApplication.cs:103` | `?? PermissionPolicy.Default` 硬编码 | ✅ 正确 |
| `RunOptions.cs:27-28` | 「Null falls back to config permission_policy」 | ❌ 注释错误，删 |
| `permission-policy-design.md` §4.4 / §4.5 | config.json 参与解析链 | ❌ 滞后，标注废弃 |
| `cli-runtime-foundation-design.md` §6 Step 2a:217 | `run --permission-policy > config.json > Default` | ❌ 滞后，改为两级 |

结论：解析链只有两级 **`--permission-policy > Default`**。策略是会话/任务级的，不入全局配置——这是 Step 2a 实施时的拍板，两份设计文档未跟上。

## 4. 已拍板：裁剪名单直接删（选项 A）

**决策**（元培 2026-11-13）：`NonInteractiveDeniedTools` 直接删除，**不**新增 `reader` 模板。「安全只读批处理」由现有 `explorer` / `researcher` 等 profile 模板表达。

理由：现有模板已覆盖只读调研场景，新增模板有维护成本；若将来确有「纯只读且无网络」的需求再补。

曾评估的选项 B（删名单同时新增 `reader` 只读模板：read_file / grep / glob / whereami / todo_write）不采纳。

影响：D3 无前置依赖，可直接实施；§7 不需要新增模板相关测试。

## 5. 实施步骤

按依赖排序，每步可独立验证：

1. `RunOptions.cs`：删 `RunPermissionMode` 枚举与 `RunRequest.Permission`；修正 `:27-28` 注释
2. `RunCommand.cs`：删 `--permission-mode` 选项与解析（`:95` / `:178-183`）；stdin-task 分支的键从 mode 换到 policy（**保留** `ReadToEndAsync` 与显式 UTF-8 解码）；修正 `:19` argument 描述
3. `CliAgentRuntime.cs`：删 `CreateNonInteractiveRunToolRegistry()` 与 `NonInteractiveDeniedTools`（含三个私有分组名单，确认无其他引用后一并删）
4. `RunApplication.cs`：
   - `:120-122` 工具集恒取 `CreateHostToolPool()`
   - `:123-136` ask_user 按 policy 二选一
   - `:227` 审批钩子条件改为 `resolvedPolicy == Default`
   - `:634-636` 互斥条件改为 `Default && profile`，文案改指策略
   - 新增 D4 快速失败守卫
5. 文档同步：底座 §5.1:204 / §6 Step 3:237 / §6 Step 2a:217；`permission-policy-design.md` §4.4 / §4.5
6. desktop 侧：每次 spawn 传 `--permission-policy`，移除 `--permission-mode`

## 6. 破坏性变更与 desktop 协同

| 变更 | 影响 | 缓解 |
|---|---|---|
| 删 `--permission-mode` | desktop 现有 spawn 参数失效 | 与 desktop 排期对齐，同批发布 |
| 裸 run 默认 Default | 无宿主时从「跑完」变「报错」 | D4 报错文案指向 full-access / profile |
| stdin-task 换键 | Default 下不可管道传 task（与今天 Ipc 一致） | FullAccess 保留管道能力；`--help` 说明档位条件 |
| 删裁剪名单 | 裸 run 工具集从受限变全量 | D4 守卫兜住：无宿主直接报错，不会静默放开 |

**建议**：`run.started` 带上生效 policy，让桌面自检是否漏传。底座 §6 Step 3:236 的「忘传 permission 静默退化」陷阱在通道恒 Stdio 后已大幅弱化，但 policy 漏传仍会落 Default。

## 7. 测试计划

**更新**：现有引用 `RunPermissionMode` / `NonInteractiveDeniedTools` 的测试（`RunProtocolTests`、`RunIpcPermissionTests`、`RunIpcAskTests` 等）。

**新增**：

- profile run 在 Stdio 通道下可用（D2 回归，防「互斥误杀」）
- `--permission-policy default --profile x` 报错
- FullAccess + profile 正常，no-op ask 生效
- Default 无宿主快速失败（D4）
- Default + 无 task → 报错指向参数 / `--task-file`；FullAccess + 管道 task → 正常读取（D5 换键）
- AllowAlways 跨档位继承（D7）

**实弹**：desktop 回归（审批弹窗 → allowAlways → resume 零审批）+ 裸 run 报错文案 + `run --profile explorer` 全链路。

## 8. 关联文档

- `cli-runtime-foundation-design.md` §2（两轴模型）、§2.1（工具三档）、§5.1、§6 Step 3
- `permission-policy-design.md` §3（概念模型）、§5.2（AskUser）、§Phase 2
- `agent-invocation-design.md`（profile / 静态预授权）

---

*由 Insighta 于 2026-11-13 撰写，同日经元培评审后实施（CLI 侧）；desktop 协同项见 §6。*