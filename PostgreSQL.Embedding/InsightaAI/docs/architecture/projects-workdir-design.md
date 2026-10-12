# Projects 与工作目录设计（projects.json）

> 状态：实施中（设计稿 2026-10-09，进度更新 2026-10-12）。目标是为 Percho 桌面提供"选项目 → 会话归属项目 → 按项目加载会话"的完整链路，并解决工作目录在 CLI / Agent 层的显式传递问题。
>
> 进度（2026-10-12）：桌面左侧边栏**会话列表与项目列表已可加载**；**删除项目 bug 已修复**（`project remove`）；**历史会话读取/加载未支持**（桌面打开历史会话待 P2.3 `getSessionMessages`，见 `percho-kernel-swap-design.md` §7.1）。

## 背景

Percho 桌面端允许选择一个目录作为 workspace 打开，一个 workspace 即一个项目。当前缺少两块基础设施：

1. **项目列表**：桌面没有可供选择的项目清单，每次只能手选目录。
2. **按项目加载会话**：会话与项目之间没有显式关联，无法按项目分组、筛选历史会话。

设计思路：在 `~/.insighta/` 下新增 `projects.json` 作为项目注册表；会话创建时记录 workdir 并与项目关联，使会话自动收敛到同一项目下。

## 现状

### CLI 侧（InsightaAI 仓）

| 组件 | 现状 | 位置 |
|------|------|------|
| 会话工作目录记录 | `SessionRecord.WorkDir` 已存在，JSONL / Postgres 双存储创建会话时写入 | `src/InsightaAI.Agent/Storage/StorageModels.cs:36` |
| Agent 工作目录来源 | `AgentFactory` 用 `Directory.GetCurrentDirectory()`（进程 CWD）填充 `AgentConfig.WorkingDirectory`，是唯一写入点 | `src/InsightaAI.Agent.Cli/Services/AgentFactory.cs:66` |
| `AgentConfig.WorkingDirectory` 消费者 | 当前唯一消费者是 `LoadAgentsMd()`（读工作目录下的 AGENTS.md）；bash / 文件工具走进程 CWD | `Agent.cs` |
| 按目录续接 | `-c/--continue` 经 `GetLastSessionForWorkDirAsync(workDir)` 按 WorkDir 精确匹配找最近会话 | Storage 层 |
| run 协议 | `RunRequest` 字段为 Input / SessionId / ProfileId / AllowedToolNames / Permission / Thinking，**无 cwd / workdir**——协议层工作目录不可见 | `RunCommand.cs:96-104` |
| 会话列表 | `sessions list` 无按项目/目录过滤，无 JSON 输出 | — |

### Desktop 侧（InsightaAI.Agent.Desktop 仓）

- `agent-host.ts` 的 `SpawnRunOptions` 已有 `cwd` 字段，spawn 时显式传给子进程（L41、L108）；`bridge.ts` 的 `prompt()` 以 `cwd: cwd || this.options.defaultCwd` 透传。桌面 → CLI 的工作目录传递**链路已通**（进程级、隐式）。
- 已存在 `workspaces.json`（`~/.pi/agent/workspaces.json`，Pi 域）：`projects: Record<rootPath, { roots[], allowed[] }>`，是**权限域**注册表（多根路径边界 + allowAlways 记忆），被 permission 体系保护（`PROTECTED_FILES`）。它与本项目要建的"项目清单"**语义不同**，不应混用。

### 缺口总结

1. 无项目注册表：`projects.json` 不存在，CLI / 桌面都没有项目列表的权威来源。
2. 会话 → 项目无关联：`SessionRecord` 只有裸 WorkDir 字符串，无 ProjectId。
3. resume 不校准工作目录：`--session <id>` resume 时 CLI 在当前进程 CWD 下跑旧会话。若桌面已切换 workspace，AGENTS.md 加载错目录、bash 在错误目录执行。
4. run 协议工作目录不可见：新会话的工作目录只能靠 spawn cwd 隐式传递，协议与日志均无法表达。

## 方案

### 核心模型

- **`projects.json` 是项目身份的权威注册表**。先有项目，再有会话。
- **项目身份 = 独立 ID（12-hex，与 `SessionRecord.Id` 同风格），生成后不变**；`path` 是可变定位属性，兼任 upsert 的查找键（归一化匹配）。同一目录天然复用同一项目；目录移动 / 改名只需更新 path，ID 与历史会话归属不丢。
- **会话围绕项目收敛**：新会话传入 workdir → 命中注册表则复用既有项目；resume 时项目与 workdir 从已存在的会话记录反查，不依赖进程 CWD。

### 数据结构：`~/.insighta/projects.json`

```json
{
  "version": 1,
  "projects": [
    {
      "id": "9f2c4a8e71b3",
      "path": "D:\\work\\insightaai",
      "name": "InsightaAI",
      "createdAt": "2026-10-09T08:00:00Z",
      "updatedAt": "2026-10-09T12:30:00Z"
    }
  ]
}
```

- `id`：项目身份，12-hex（`Guid.NewGuid().ToString("N")[..12]`，与 `SessionRecord.Id` 同风格），生成后不变；会话经 `ProjectId` 引用它。
- `path`：归一化绝对路径（`Path.GetFullPath` + 去尾分隔符），upsert 的查找键；目录移动经 `project move` 更新。
- `name`：显示名，默认取目录名，允许用户改（`project rename` 或桌面端改名），不影响匹配。
- `updatedAt`：项目被引用时刷新（新会话命中 / resume / `project open`），供 UI 排序"最近项目"；与 `SessionRecord.updated_at` 命名对齐。
- 读写策略：损坏 / 缺失文件视为空注册表（宁可重问，不放大状态），对齐 `SessionToolPermissionStore` 的容错口径；原子写（临时文件 + `File.Move`）。

### 路径归一化（前置依赖）

Windows 下大小写不敏感、分隔符混用、尾斜杠、`\\?\` 前缀都会导致匹配静默 miss。统一规则：

```
normalize(path) = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)
比较与去重：OrdinalIgnoreCase（Windows）/ Ordinal（其余平台）
```

`GetLastSessionForWorkDirAsync` 的现有精确匹配也应迁到同一归一化，否则 `-c` 在路径书写差异下已经存在 miss 风险。

### 会话与项目的关联

`SessionRecord` 新增可选字段 `ProjectId`（存量会话为 null）：

- **写入**：新会话创建时，WorkDir 归一化后查 `projects.json`；命中 → 写入对应 `ProjectId`；未命中 → 按开放问题 Q1 的策略处理（推荐自动注册并写入）。
- **查询**：按项目列会话时 `ProjectId` 精确匹配优先，`WorkDir` 归一化匹配兜底（覆盖注册前产生的存量会话）。双通道保证收敛；`path` 变更不影响 `ProjectId` 引用。

### ProjectStore

引入薄接口 `IProjectStore` + CLI 默认实现 `JsonProjectStore`（读写 `~/.insighta/projects.json`，原子写），避免命令面与会话创建链路各自散落文件解析逻辑：

- **接口面窄**：`List` / `Resolve(idOrPath)`（12-hex 精确 → 归一化 path）/ `Upsert(path)`（命中刷新 updatedAt、未命中注册并生成 id）/ `Touch(id)` / `Move` / `Rename` / `Remove`；不做万能袋子（对齐 `IToolPermissionStore` 原则）。
- **分层约束（三层各管各的）**：Agent 运行时（`Agent` / `AgentConfig` / AgentLoop）**零项目概念，只知 workdir**；Storage 层 `SessionRecord` 新增可选 `ProjectId` 字段，纯数据落盘，不解释语义；CLI 层 `IProjectStore` 持有全部项目逻辑——宿主（RunCommand / ChatCommand）在会话创建前经 store 解析出 ProjectId，作为参数传入 `CreateSessionAsync`。
- **消费边界**：桌面经 CLI 命令面消费（契约原则），不直接读文件；将来若出现 Postgres / 远程注册表需求，换实现即可。

### 链路行为

**新会话（桌面 / 显式传 workdir）**

1. CLI 新增 `--workdir <path>` 参数（`run` 与 `chat` 共用；命名与 `SessionRecord.WorkDir` 对齐，不叫 `--cwd`，避免与"进程当前目录"混淆）。
2. CLI 启动时若指定 `--workdir`：归一化 → upsert `projects.json`（命中复用 `ProjectId`，未命中注册新项目）→ `AgentConfig.WorkingDirectory` 与工具基准目录均采用该值（推荐实现为进程级 `Directory.SetCurrentDirectory`，一行使 bash / 相对路径 / AGENTS.md 全部自然生效）。
3. 会话创建：`SessionRecord` 写入 WorkDir + ProjectId。
4. 桌面侧：spawn 继续传 `cwd`（子进程基准）+ `--workdir`（协议显式化）；两者并存时以 `--workdir` 为准，`cwd` 作为未指定时的回退（等值于现状，桌面不传也不回归）。

**resume（`--session <id>`）**

1. 按 id 加载会话，读出 `WorkDir`（+ `ProjectId`）。
2. 校准：若 `WorkDir` 目录存在 → CLI 将进程 CWD 重置为该 WorkDir，AGENTS.md / bash 基准回到会话所属项目；目录不存在 → 警告并保留当前 CWD（见边界情况）。
3. 刷新 `projects.json` 对应项的 `updatedAt`。
4. resume 不传 `--workdir`：项目归属完全由已存在会话决定，忽略进程 CWD。

**CLI 手动会话（终端直接 `insighta chat`，无 `--workdir`）**

- 维持现状语义：CWD 即工作目录，会话照记 WorkDir；是否自动注册项目遵循 Q1 统一策略。终端用户不被 projects.json 强制约束，未注册会话不出现在任何项目分组（桌面如需展示可用 `--project unfiled` 之类的虚拟分组，非必须）。

### CLI 命令面

沿用"CLI 命令面作为契约"的原则（对齐 P2.5 `config` 子命令），项目注册表管理走独立命令域，不塞进 `config`：

```
insighta project list [--json]
insighta project add <path> [--name <name>]     # 已存在 → 拒绝（幂等入口用 open）
insighta project open <path>                    # upsert 语义：命中刷新 updatedAt，未命中注册
insighta project rename <id-or-path> <name>
insighta project move <id-or-path> <newPath>    # 仅更新 path；ID 不变，历史会话归属保留
insighta project remove <id-or-path>            # 守护：仅移除注册，不删目录、不动历史会话（其 ProjectId 保留，回退 WorkDir 匹配）
insighta sessions list --project <path-or-id> [--json]   # ProjectId 优先 + WorkDir 归一化兜底
```

`--json` 投影 camelCase，供桌面选择器与会话列表直接消费；变更类子命令以 exit code + stderr 为信号。`<id-or-path>` 解析：12-hex 精确匹配 `id` 优先，未命中则归一化 `path` 匹配——人类可敲路径，脚本/桌面持 id 稳定引用。

### 与 Pi workspaces.json 的关系

| | `~/.pi/agent/workspaces.json` | `~/.insighta/projects.json` |
|---|---|---|
| 语义 | 权限边界（多根 roots + allowAlways 记忆） | 项目清单（UI 选择器 + 会话分组） |
| 消费方 | permission 体系（受保护文件） | CLI project/sessions 命令、桌面 UI |
| key | 归一化绝对路径 | 归一化绝对路径 |

两者职责不同，**分开维护**；key 归一化规则保持一致，桌面选择目录时可同时登记两边（permissions 侧已有 `addWorkspaceRoot` 入口）。

## 边界情况

- **目录移动 / 改名**：首选 `project move <id> <新路径>`——仅更新 path，ID 不变，历史会话经 ProjectId 归属无损。若目录已被外部改名且未跑 move：resume 时校准失败 → Warning + 保留当前 CWD（不阻塞会话），事后 `project move` 补救即可，无需 remove + 重建。
- **`projects.json` 损坏**：视作空注册表 + Warning；写操作以内存态重建覆盖（宁可丢注册表，不阻塞会话）。
- **`--workdir` 指向不存在的目录**：拒绝启动（exit 1），不做自动创建——目录合法性是宿主（桌面/用户）的责任。
- **同一目录并发写**：`projects.json` 单文件原子替换；跨进程并发（多 CLI 实例）为低频场景，last-wins 可接受，不做文件锁。

## 已决事项（2026-10-09）

- **Q1：新会话 workdir 未注册时自动注册（upsert 语义）。** 与"自动收敛"目标一致，桌面"先选后开"流程不受影响，终端用户零成本获得项目分组；临时目录噪音用 `project remove` 清理。
- **Q2：`sessions list --json` 附带 workDir/projectId 字段。** 桌面渲染历史会话卡片需要。
- **Q3：`-c/--continue` 的 WorkDir 匹配一并切到归一化比较。** 与 storage 层改动同批完成。

### 存量迁移

首次部署时从 `sessions.jsonl` 索引迁移生成初始 `projects.json`：按 WorkDir 归一化分组全部历史会话（同 id 多行取 `updated_at` 最新），每组生成新的 12-hex 项目 `id`，`createdAt` 取组内最早 `created_at`，`updatedAt` 取组内最新 `updated_at`，按 `updatedAt` 降序。迁移只在 `projects.json` 不存在时执行，保证幂等。

已于 2026-10-09 执行：493 条索引 → 228 个有效 work_dir 会话 → 16 个项目（`~/.insighta/projects.json`）。噪音构成：`src/.../bin/Debug/net9.0` 下 68 个会话（CLI 从构建输出目录直接执行，CWD 为 bin 目录——`--workdir` 落地后桌面场景自然消除）、Temp 冒烟目录、家目录/桌面散会话；均保留，由 `project remove` 按需清理。

## 落地顺序

1. **路径归一化 util + storage 匹配改造**（含 Q3 的 `-c` 迁移）——纯正确性修复，独立可验。
2. **resume WorkDir 校准**——修 AGENTS.md / bash 基准错位，桌面多项目切换的正确性前提。
3. **projects.json 存储 + `project` 命令域**——项目注册表契约落地。
4. **`--workdir` 参数 + SessionRecord.ProjectId 写入 + `sessions list --project`**——会话收敛闭环，桌面接入。
5. （可选后置）run 协议事件透出 ProjectId，供桌面会话卡片直接消费。
