# Storage 目录与命名空间重构设计

> 目标：让 `InsightaAI.Agent` 的 `Storage/` 目录遵循「目录 = 命名空间」规则（与
> `cli-services-organization-design.md` §3.1 一致），按语义域拆分单一大命名空间。
> 性质：纯移动 + 命名空间变更，零行为变更。

## 1. 动机

Session/Project 改造落地后 `Storage/` 已有 18 个文件、单一命名空间
`InsightaAI.Agent.Storage`，混着四类职责：

- 通用文件基建（AtomicFile、FileMutex、StorageJson、PathNormalizer）——其中
  `AtomicFile` 已被 Storage 之外消费（SessionMemoryHook、SessionTodoStore、SessionsCommand），
  "存储专属" 名不副实；
- Session 域（store/manager/directory provider + message store + converters）；
- Project 域；
- Todo 域（被 Tools / Stop / SystemPrompt / CLI 消费，非纯 Session 附属）。

外部引用面：core 12 文件 + CLI 15 文件 + 测试 45 文件 = 72 文件引用
`Agent.Storage`。Session/Sqlite store 后续还会增长，现在拆比以后拆便宜。

## 2. 目标树

```
src/InsightaAI.Agent/
  Common/                     新建（与 Abstractions/ 平级）
    AtomicFile.cs                     (含 JsonStateFile)  → InsightaAI.Agent.Common
    FileMutex.cs                                          → InsightaAI.Agent.Common
    JsonlFileIo.cs                    (StorageJson)       → InsightaAI.Agent.Common
    PathNormalizer.cs                                     → InsightaAI.Agent.Common
  Storage/
    Sessions/                                             → InsightaAI.Agent.Storage.Sessions
      ISessionStore.cs
      ISessionManager.cs
      ISessionDirectoryProvider.cs
      DefaultSessionDirectoryProvider.cs
      SessionManager.cs
      IMessageStore.cs
      JsonlMessageStore.cs
      MessageConverters.cs
      JsonlSessionStore.cs
      SqliteSessionStore.cs
    Projects/                                             → InsightaAI.Agent.Storage.Projects
      ProjectStore.cs               (IProjectStore + JsonProjectStore)
      SqliteProjectStore.cs
    Todos/                                                → InsightaAI.Agent.Storage.Todos
      ITodoStore.cs                 (TodoStatus/TodoItem/TodoListState + converter)
    StorageModels.cs                                      → InsightaAI.Agent.Storage（保留根）
```

`StorageModels.cs` 保留在 Storage 根：`SessionRecord` / `MessageRecord` /
`ContentItem` 族是 Session 与 Message store 共用的 wire 模型，两个子域均引用；
放任一子域都会造成反向耦合，放根最自然（类似 `Context/ContextManager.cs` 的做法）。

## 3. 命名映射（历史条目旧名解析）

| 旧（本文件历史中） | 新 |
|---|---|
| `InsightaAI.Agent.Storage` 内的 AtomicFile / JsonStateFile / FileMutex / StorageJson / PathNormalizer | `InsightaAI.Agent.Common` |
| Session 域类型 | `InsightaAI.Agent.Storage.Sessions` |
| Project 域类型 | `InsightaAI.Agent.Storage.Projects` |
| Todo 域类型 | `InsightaAI.Agent.Storage.Todos` |

## 4. 撞名核对

新增子命名空间前核对父命名空间树中的同名类型（CS0118 教训）：

- `Common`：父树（`InsightaAI.Agent`）无同名类型。✓
- `Sessions` / `Projects` / `Todos`：`Storage` 及 `Storage.*` 内无同名类型。✓
- `InsightaAI.Agent.Storage.Storage` 形态不存在，无自引用风险。✓

## 5. 阶段与核对纪律（沿用 CLI 重构流程）

1. **阶段 1**：`git mv` 四个基建文件 → `Common/`，改命名空间，编译器驱动补 using（先 src 后 tests）。
2. **阶段 2**：`git mv` Session 域 10 文件 → `Storage/Sessions/`，改命名空间，补 using。
3. **阶段 3**：`git mv` Project 域 2 文件 → `Storage/Projects/`；Todo 1 文件 → `Storage/Todos/`，补 using。
4. 每阶段完成条件：构建 0 错误；三绿（构建 + 全量测试 + lint）后 commit。
5. 收尾对照本设计 §2 核对文件集与命名空间零漂移；所有 move 必须被 git 识别为 R。

## 6. 明确不做

- 不改任何类型签名、文件名、磁盘存储路径（`~/.insighta/...` 布局不动）。
- 不动 `Storage.Migrator` 的行为（仅跟随命名空间更新引用）。
- 不在此轮新增抽象或策略；`ISessionStore` 双实现（Jsonl/Sqlite）的取舍是另一件事。
- desktop 仓不受影响（协议/落盘格式零变更）。

## 7. 后续吸收（同轮追加，2026-12-04）

CLI `Services/Sessions` 的三个纯存储类零 CLI 依赖（只引用 core 的
JsonStateFile / TodoStatusWire / ITodoStore / IToolPermissionStore），
为让其他宿主（desktop、未来 Orchestrator）不经 CLI 即可获得会话级存储，
吸收进 core：

| 文件 | 旧位置 | 新位置（命名空间） |
|---|---|---|
| SessionPathGuard.cs | Cli/Services/Sessions | `Agent/Common/`（InsightaAI.Agent.Common） |
| SessionTodoStore.cs | Cli/Services/Sessions | `Agent/Storage/Todos/`（InsightaAI.Agent.Storage.Todos） |
| SessionToolPermissionStore.cs | Cli/Services/Sessions | `Agent/Security/`（InsightaAI.Agent.Security，与 IToolPermissionStore 契约同处） |

测试同步迁移：SessionPathGuardTests → Tests/Common、SessionTodoStoreTests →
Tests/Storage、SessionToolPermissionStoreTests → Tests/Security。
`ChatSession` / `SessionWorkDir` 为真 CLI 业务，保留不动。