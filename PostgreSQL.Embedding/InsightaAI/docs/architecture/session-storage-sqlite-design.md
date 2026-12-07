# 会话索引 SQLite 化与 Project 内化设计

> 状态：**P1-P5 全部完成**（2026-12-03/04 实施，2026-12-07 与元培确认收口）。定稿（2026-12-03，pi 二轮复审后落字；一轮 5M/9m/3N + 二轮 3m/2N 全部处置；D1-a 拍板）
> Review：pi-coder 2026-12-03 一轮（5 Major / 9 Minor / 3 Nit，`pi_sessions/d2376a946b294e69bf2b05f37829368d/`）+ 二轮复审（0 Major / 3 Minor / 2 Nit，`pi_sessions/b4463c4011804e2387917a2740423738/`），全部处置
> 关联：`agent-invocation-design.md`、`agent-security-design.md`、AGENTS.md「Memory 索引与活跃快照」

## 1. 背景与动机

### 1.1 现状

| 设施 | 位置 | 形态 | 规模（2026-12-03 实测） |
|------|------|------|------|
| 会话索引 | `~/.insighta/sessions/sessions.jsonl` | JSONL 追加 + 全量重写 | 593 会话 / ~243 KB |
| 项目注册表 | `~/.insighta/projects.json` | 整文件 JSON | ~6.7 KB |
| 长期记忆 | `~/.insighta/memories/memories.db` | SQLite FTS5 (trigram) | 已是 SQLite |
| 会话正文 | `~/.insighta/sessions/{id}/messages.jsonl` | JSONL | desktop 直读协议 |
| 会话权限 | `~/.insighta/sessions/{id}/permissions.json` | JSON | Insighta 侧维护 |
| 会话 Todo | `~/.insighta/sessions/{id}/todos.json` | JSON | desktop 直读协议 |

### 1.2 问题

1. **性能**：`UpdateSessionAsync` 是跨进程 FileMutex + 临时文件 + 原子替换的**全量重写**；`ReadAllSessionsAsync` 每次全量读入内存再 LINQ 过滤/排序/分页。会话规模线性劣化，每轮 turn 结束都可能触发重写。
2. **职责混合**：`JsonlMessageStorage` 同时承担 SessionRecord 索引、Message 持久化（含**索引回写副作用**：MessageCount/UpdatedAt）、会话目录布局三种职责。
3. **Project 未内化**：`IProjectStore` 在 CLI 层（且为两处 `static readonly` 直接 new，非 DI）；Agent 运行时只知 workdir 不知 projectId；长期记忆的 `project` 字段依赖 LLM 自行生成，不可靠、不一致。
4. **形态分裂**：记忆已是 SQLite，会话/项目还是 JSON 文件，两套并发控制语义并存。

### 1.3 desktop 消费面结论（explorer 调研，2026-12-03）

- desktop **不直读** `sessions.jsonl` / `projects.json`：全部走 `insighta sessions list/rename/delete --json`、`config ... list --json` 命令契约（`packages/backend/src/insighta/session-catalog.ts`、`session-ops.ts`，纪律注释明文"桌面不直读"）。
- desktop **直读** `sessions/{kernelId}/messages.jsonl` 与 `todos.json`（内容文件只读）。
- desktop **零 SQLite 访问**（含 memories.db）。

**推论**：CLI 命令面输出契约不变，索引层换 SQLite 对 desktop 完全透明。messages.jsonl / todos.json 落盘协议冻结。注意 `sessions list --json` 的 `messageCount`（desktop 契约，测试锁定）与 `thinkingLevel`（从 `model_overrides` 计算的投影）必须忠实回读。

## 2. 目标与非目标

### 2.1 目标

- G1 拆分存储职责：`ISessionStore` / `IMessageStore` / `ISessionDirectoryProvider` 三分，Message 落盘格式零变化。
- G2 新增 `SqliteSessionStore` + `SqliteProjectStore`：索引查询/排序/分页下推 SQL。
- G3 统一数据库 `insighta.db` + 一次性迁移工具 `insighta migrate-storage`。
- G4 Project 内化到 Agent 层，`save_memory` 的 project 参数由宿主权威填充。

### 2.2 非目标

- 不动 `messages.jsonl` / `todos.json` / `permissions.json` / 会话目录树布局。
- 不做会话正文全文检索（§9）。
- 不改记忆召回 trigram 门槛与打分策略。
- **不顺带**做会话目录惰性创建（#54 另行处理）。
- `PostgresMessageStorage`（180 行，零引用）随 P1 一并**退役删除**，不跟着拆。

## 3. 存储职责拆分（v2：补齐副作用归属）

### 3.1 接口拆分与副作用归属

```
IMessageStorage（退役）
    ├── ISessionStore              索引：Create/Get/GetMain/GetSessions/GetLastForWorkDir/Update/UpdateTitle/Delete
    │                              + RecordMessagesAppendedAsync(id, delta) / RecordMessagesClearedAsync(id)
    ├── IMessageStore              正文：AddMessage/GetMessages/ClearMessages（纯消息，不回写索引）
    └── ISessionDirectoryProvider  GetSessionDirectory(id) + EnsureCreated(id)
```

三个隐藏副作用（pi M1/M4 + Q5 处置）：

1. **消息计数跨库耦合（M1）**：现 `AddMessageAsync`/`ClearMessagesAsync` 在 FileMutex 内回写索引（MessageCount++ / UpdatedAt 刷新）。拆分后 `IMessageStore` 不再回写；`ISessionStore` 新增 `RecordMessagesAppendedAsync` / `RecordMessagesClearedAsync`（单行原子 UPDATE），编排点共 4 处（pi 二轮 Minor-1 补齐）：`Agent.cs:721`（持久化回调）、`Agent.cs:763-768`（compaction）、`ChatSession.ClearAsync()`（:117，/clear 路径——现实现把 MessageCount 重置 0，不接线则 /clear 后计数不回落、标题生成门槛行为分叉）、`ChatSession.ReplaceMessagesAsync`（:123）。**明示边界**：追加与计数不再原子，计数漂移可容忍（`messageCount` 仅作列表展示与标题生成门槛，非权威）。
2. **删除顺序（M4）**：现实现是**先删目录、失败保留索引并抛出**（防孤儿目录的刻意纪律）。`DeleteSessionAsync` 编排归 `SessionsCommand`（唯一调用方），顺序保持：先删目录（含 messages.jsonl，无需单独 Clear），成功后删索引行；目录删除失败时索引保留并抛出。**不得**写成"先删索引"。
3. **目录创建（Q5）**：拆分后 `CreateSessionAsync` 不再建目录。现有三个调用点（`ChatSession.CreateAsync:155`、`RunApplication.cs:568`、`CliInsightaSubagentAdapter.cs:326`）必须显式调 `SessionDirectoryLayout.EnsureCreated`。P1 验收加一条：新会话后 messages.jsonl 可写（`AddMessageAsync` 是 FileMode.Append，目录缺失即 DirectoryNotFoundException）。

core 依赖面：`Agent.cs:721/763` 自持 `IMessageStorage`（持久化回调 + compaction 重写）——拆分动的是 core 依赖，不只是 CLI。

### 3.2 Message 路径冻结

- `JsonlMessageStorage` 收缩为 `IMessageStore` 实现：messages.jsonl 追加/读取/Clear + 目录布局委托。序列化格式、`MessageConverters`、source 投影原样保留。
- **并发假设（m3）**：现同会话跨进程 append 被 FileMutex 全局串行；拆分后保护消失。明示"一会话一进程"假设（run 子进程 IPC 模式独占会话、chat 单进程），不保留轻量锁；若未来出现同会话多写者，再引入会话级文件锁。

### 3.3 消费方注入（v3 改向：窄门面）

**v3 落地推翻 v2 的"双注入、不设门面"**（§8-Q1 有补记）：实施中发现 CLI 消费方的注入矩阵比预判耦合——`CliAgentRuntime` 组合两个 subagent adapter、`ChatSession.LoadAsync`/`CreateAsync` 同时需要索引族与消息族、`SessionsCommand` 需要纯索引查询透传。双注入会导致调用方自己组合两个 store 的编排知识，门面反而收敛。终态：

```
IMessageStorage（已退役，c017b50）
    ├── ISessionStore              索引族（含 RecordMessagesAppended/Cleared）
    ├── IMessageStore              正文族（纯消息，不回写索引）
    ├── ISessionDirectoryProvider  目录布局私有细节
    └── ISessionManager            窄门面（SessionManager 组合三者）
                                   写侧编排：AddMessageAsync / ReplaceMessagesAsync /
                                   ClearMessagesAsync / DeleteSessionAsync（目录先于索引）
                                   纯透传：GetSessionAsync / GetMainSessionAsync /
                                   GetSessionsAsync / GetLastSessionForWorkDirAsync /
                                   UpdateSessionTitleAsync / GetSessionDirectory
```

- `Agent` core 只依赖 `ISessionManager`（`AgentBuilder.WithSessionManager`），永不见 ISessionStore；计数同步完全内化于门面（§3.1 三点由 SessionManager 编排，不是调用方责任）。
- compaction 用 `ReplaceMessagesAsync` 批量替换（过滤 System 后 `ToMessageRecord`），替代旧的 Clear+循环。
- `CliPiSubagentAdapter` 只做路径派生，收 `ISessionManager?` 经 `GetSessionDirectory`（null → 全局 pi_sessions 兜底根）。
- **防门面复活条款修正**：门面允许存在，但**不得成为万能袋子**——新能力优先进三个 store 契约，门面只组合既有成员；编排逻辑（计数、删除顺序）只属于 SessionManager。
- pi review m2（DI 收窄）：P4 装配切换时把 ISessionStore/IMessageStore/ISessionDirectoryProvider 撤出公共容器（生产消费方全部走 ISessionManager；参数化测试经测试工厂 `TestSessionStorage.CreateManager` 自行组装）。

## 4. SQLite 会话索引（SqliteSessionStore）

### 4.1 数据库与连接

- 文件：`~/.insighta/insighta.db`；引擎 `Microsoft.Data.Sqlite`（已引用）。
- **连接参数（m2 处置）**：连接串显式 `Cache=Private`（默认，**不照抄** `SqliteMemoryProvider` 的 `Cache=Shared`——shared cache 的 SQLITE_LOCKED 表级锁不被 busy handler 重试，多进程隐患）；显式 `busy_timeout`（或依赖 Microsoft.Data.Sqlite 默认 30s 命令超时兼任，文档注明）；**自行设置 `PRAGMA journal_mode=WAL`**（memory provider 没设，对齐拿不到 WAL）。

### 4.2 表结构（v2）

```sql
CREATE TABLE IF NOT EXISTS sessions (
    id                  TEXT PRIMARY KEY,
    title               TEXT,
    model               TEXT NOT NULL,  -- legacy fallback：仅存量无 overrides 记录使用（见下）
    provider            TEXT NOT NULL,  -- 同上
    user_id             TEXT,
    work_dir            TEXT,           -- 应用层 Normalize 后的值；查询侧同样先 Normalize
    project_id          TEXT,
    parent_session_id   TEXT,
    parent_invocation_id TEXT,
    invocation_id       TEXT,
    message_count       INTEGER NOT NULL DEFAULT 0,
    model_overrides     TEXT,           -- JSON 文本；序列化器与 JsonOptions 同参（camelCase enum / 大小写不敏感读回），thinkingLevel 投影依赖忠实回读
    created_at          TEXT NOT NULL,  -- 存储为 "O" 定长格式；实体层为 DateTime（见下）
    updated_at          TEXT NOT NULL   -- 同上
);
CREATE INDEX idx_sessions_updated_at ON sessions(updated_at DESC, id);
CREATE INDEX idx_sessions_project    ON sessions(project_id);
CREATE INDEX idx_sessions_main       ON sessions(parent_session_id, updated_at DESC); -- 配合写侧归一 '' → NULL（见下）
```

时间戳口径（M3 处置 + 元培拍板 2026-12-03）：SQLite 无原生日期类型，列物理上是 TEXT。**边界约定：实体类/模型层用 `DateTime`，存储层用定长 "O" 格式字符串**；Kind 纪律（pi 二轮 Minor-2）：写边界统一 `DateTime.UtcNow`、迁移读入后 `ToUniversalTime()` 归一（Local 输出 `+08:00`、Unspecified 无后缀，混合后定长字典序又不等时间序——M3 病灶换形式回归），读回 `DateTime.Parse` 与 `SqliteMemoryProvider.cs:528` 同款（`SqliteMemoryProvider.cs:340` 同款）——`SqliteSessionStore` 读写处统一转换，消费方与输出投影（SessionJsonItem）无感。**不沿用** JSONL 现口径：实测存量小数位 4/5/6/7 位混合（1/11/120/1054 行），变长 ISO 字符串字典序 ≠ 时间序，SQL `ORDER BY` 会静默选错 resume 会话。排序一律附 `id` tiebreaker（LINQ 稳定排序，SQLite 无副键顺序未定义）。

model/provider 列定位（元培 2026-12-03）：现模型信息事实源是 `model_overrides`（`SessionsCommand.cs:645` 投影注释自认"过渡形态，后期移除"），两列纯冗余候选。**保留但降级为 legacy fallback**：5 处 `{provider}/{model}` 种子 fallback（SessionsCommand:438、ChatApplication:507、RunApplication:203/593、ChatSession:56）依赖存量无 overrides 记录，迁移一次性把无 overrides 的老会话回填 `ModelOverrides` 后两列即可退役（列入 §9 演进项，不在本期删除）。

work_dir 匹配（m1 处置）：`PathNormalizer.Matches` 在 Windows 是 OrdinalIgnoreCase，SQL `=` 是 BINARY——语义收窄。处置：查询侧先 Normalize；实测带 work_dir 会话 252 个、distinct 仅 21 个值，零大小写/分隔符变体（写入侧已归一），差异接受并在代码注释明示。projects 表同理（§6.2 `path_key`）。

parent 过滤（m4 + pi 二轮 Nit-2 处置）：**写侧归一——空串统一写 NULL**（实测存量 0 行空串，成本零），查询用 `parent_session_id IS NULL`，同时消掉 `IsNullOrWhiteSpace` ↔ SQL 视差与表达式索引问题（COALESCE 表达式索引要求查询逐字含该表达式才命中，EXPLAIN 实测 `IS NULL OR = ''` 走 SCAN）。

### 4.3 查询映射

| 方法 | SQL 形态 |
|------|---------|
| `GetSessionsAsync` | `WHERE (parent IS NULL OR ='') [AND user_id=?] ORDER BY updated_at DESC, id LIMIT ? OFFSET ?` |
| `GetLastSessionForWorkDirAsync` | 同过滤 + `work_dir=?`，`ORDER BY updated_at DESC, id LIMIT 1` |
| `UpdateSessionAsync` | 单行 UPDATE |
| `DeleteSessionAsync` | 编排归 SessionsCommand（见 §3.1-2），store 只提供索引行 DELETE |

## 5. Project 内化

### 5.1 职责下沉与装配面

- `IProjectStore` / `ProjectRecord` / `JsonProjectStore` 迁至 core（`InsightaAI.Agent.Storage`）；`SqliteProjectStore` 成为运行时主实现。
- **装配点变更是真实的（m7 处置）**：现状 `ChatApplication.cs:45` / `RunApplication.cs:39` 两处 `static readonly JsonProjectStore` 直接 new，非 DI；`SessionsCommand` 经可选参数传入。P2 改造需列出这三处 + AgentFactory 注入点。
- `ProjectStoreTests`（m9）：测的是具体类，先参数化到 `IProjectStore` 再复用于 `SqliteProjectStore`。

### 5.2 projectId 进入运行时上下文

**主导原则（pi 采纳）**：**项目归属是宿主事实，查询范围是模型意图**。写侧宿主权威，读侧显式传参优先——两条规则是同一原则的推论。

- 传递路径：SessionRecord.ProjectId → `AgentCreationOptions.ProjectId`（新增可选字段，与 SessionId 同级，`AgentCreationOptions.cs:22`）→ Agent 运行时。projectId 会话内静态，经 `ToolExecutionContext.ProjectId` 注入（与 UserId 同模式），工具执行时读取。
- **`save_memory`（写侧）**：上下文有 projectId 时宿主权威填充/覆盖，LLM 传入值不一致以宿主为准并在 tool result 附注提示（提示进回显，不进注入快照）；无 projectId 时保持 LLM 自填。
- **`search_memory`（读侧）**：**本期不做默认注入，行为与现状完全一致**（M5 处置）。理由：现状不传 project → scopeFilter 查 Private；若 P5 默认注入 12-hex projectId 做精确匹配，存量 team 记忆的 project 列是 LLM 生成的名字，永远匹配不上——**读侧收窄在 P5 当天就生效**，会静默出局。读侧引入 projectId 维度与存量数据清洗一起作为 §9 演进项，动召回前需专门校准。
- CLI `project` 命令族输出契约不变。

## 6. 统一数据库 insighta.db 与迁移

### 6.1 库范围（已拍板：D1-a，2026-12-03）

pi M2 指出 v1 自相矛盾（§6.1 说 memories.db 不动、§6.3 又要搬记忆）。**已拍板（2026-12-03，元培）：不迁移，选 D1-a**——`insighta.db` 只承载 sessions + projects 两类索引表；memories.db 保持独立不动。理由：消解矛盾、砍掉迁移工具最大风险面（FTS5 重建、访问统计、trigram 校准）；记忆库契约稳定，本期零理由动。

### 6.2 projects 表

```sql
CREATE TABLE IF NOT EXISTS projects (
    id         TEXT PRIMARY KEY,    -- 12-hex
    name       TEXT,
    path       TEXT NOT NULL,       -- 归一化展示值
    path_key   TEXT NOT NULL,       -- 小写折叠键（m1：对齐 OrdinalIgnoreCase 唯一性）
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);
CREATE UNIQUE INDEX idx_projects_path_key ON projects(path_key);
```

`JsonProjectStore` 语义（ResolveAsync id/path 双匹配、Upsert 刷新 updatedAt、Rename/Move）逐条对齐；测试经参数化复用（§5.1）。

### 6.3 迁移工具 `insighta migrate-storage`

- **范围**：projects.json（全部）+ sessions.jsonl（全部）；记忆不迁移（D1-a 拍板）。
- **幂等（m5 处置 + pi 二轮 Minor-3）**：冲突按 `updated_at` 比较且**严格新者才胜，相等 → skip（db 胜）**——迁移保留原时间戳，重跑时源与 db 相等，若平局归源会用无 overrides 的源行整行替换 423 个已回填会话，"幂等重跑零变化"验收即失败。`model_overrides` 冲突更新为 per-field 语义：**源非空才覆盖、源空保留 db 值**（防止 P3→P4 窗口期旧 CLI 继续写 jsonl 后重跑清掉回填；"一次性回填"仅在 insert 路径持久）。计数报告 inserted / updated / skipped。
- **源文件处置**：迁移成功后改名 `.migrated` 后缀归档（243 KB 完整快照，永不删）；回滚 = 改回文件名。**不写只读兜底 reader**（pi Q4 采纳：兜底是永久代码面且掩盖双事实源漂移；灾难恢复手册条目 = 从会话目录重建索引，不是代码路径）。
- **损坏行**：跳过并计数（宁缺勿错）。
- **切换策略**：显式迁移（非启动自动导入）——会话索引是运行关键路径，自动导入失败 = 全量会话不可见，fail 面太大。`insighta.db` 不存在时启动按空库创建（新装用户零迁移成本）。
- **验收**：本机 593 会话 + projects 全量迁移，幂等重跑零变化，迁移前后 `sessions list` 对账。

## 7. 记忆项目隔离（写入侧归一，本期落地）

- 写入权威链：宿主 projectId → save_memory project 字段 → memories 表 project 列。
- 存量记忆 project 字段清洗：不在本期（LLM 生成值不可信但无损可用；与读侧引入 projectId 维度同批做 §9 演进）。

## 8. 开放问题处置记录

| # | 问题 | 处置 |
|---|------|------|
| D1 | memories.db 是否迁入 insighta.db | **已拍板（2026-12-03）：不迁移，选 D1-a**——insighta.db 只承载 sessions + projects |
| Q1 | 门面 vs 双注入 | **v2→v3 改向（2026-12-03 实施）**：v2 拍板双注入，实施时发现 CLI 注入矩阵耦合（CliAgentRuntime 组合双 adapter、ChatSession.LoadAsync 双族、SessionsCommand 纯索引透传），双注入把编排知识下放调用方。终态取窄门面 ISessionManager（§3.3 v3），Agent core 单依赖，计数/删除编排内化 SessionManager。防"万能袋子"条款替代原"防门面复活"条款。pi review 对 v3 终态通过（0 Major 阻塞） |
| Q2 | 多写并发 | WAL + busy_timeout 足够，无额外排队（pi 确认） |
| Q3 | IMemoryStore 抽象 | 构造参数已存在，本期零改动（pi 确认问题消解） |
| Q4 | jsonl 只读兜底 | 不写兜底代码，.migrated 归档即快照（pi 同意） |
| Q5 | 目录惰性化 | 不顺带；EnsureCreated 三个调用点显式化（pi 同意 + 补归属） |

## 9. 演进项（不在本期）

- 会话正文全文检索（依赖 desktop 直读协议解冻）。
- search_memory 引入 projectId 维度 + 存量记忆 project 字段批量清洗（需专门校准，M5 教训）。
- 存量会话无 overrides 记录回填 `ModelOverrides` 后，sessions 表 model/provider 列退役（元培 2026-12-03 提出的冗余问题，过渡期保留作 legacy fallback，§4.2）。
- `IsInteractiveSession` 移除（TODO #50）同批装配面调整时审视本设计装配点。

## 10. 阶段划分

| 阶段 | 内容 | 验收 |
|------|------|------|
| P1 | 接口三分（ISessionStore / IMessageStore / ISessionDirectoryProvider）+ SessionManager 窄门面（v3 改向）+ core/CLI 全量切换 + IMessageStorage/PostgresMessageStorage 退役 | **已完成（c017b50 + cb9966d + 0df9143，2026-12-03）**：构建/测试/lint 三绿（Agent 611 / Cli 290 / Subagents 96 / LLM 151 / Orch 51）；pi review 2M/3m/3n 全消化；实弹三场景 PASS（run PONG messageId=落盘 id、list 对账 2=2、resume 计数 4=4 零漂移，会话 d12968814b87）。遗留：m2 DI 收窄归 P4 |
| P2 | SqliteSessionStore + SqliteProjectStore + insighta.db | **已完成（c0bc56c + ee5d830 + df500a4，2026-12-03/04）**：手写 Microsoft.Data.Sqlite（SqlSugar probe 四组变体均失败后元培拍板维持手写、移除包与死注解）；pi review approve 0M/5m/4n 全消化（Update 不覆盖 created_at spec 化、Upsert 竞态修复、path_key 分平台折叠、4 契约测试补齐）；门面契约 12 测试×双实现 + 并发冒烟；Agent 632 / Cli 300 全绿 |
| P3 | `insighta migrate-storage` 迁移工具 | **已完成（独立项目 InsightaAI.Storage.Migrator，2026-12-04）**：形态参考 Memory.Migrator（dry-run 默认 + --apply + --inspect，元培拍板不进 CLI 命令面）；实弹：596 会话（主 336 + 子 260）+ 28 projects 全量入库零损坏，源归档 .migrated，幂等重跑零变化，resume 旧会话 d12968814b87 迁移前 fail-fast → 迁移后 MIGRATED-OK 续跑 |
| P4 | CLI 装配切换（含 2 处 static new 改 DI），jsonl 退役归档 | **已完成（2026-12-04）**：Program.cs 三接口撤出公共容器（m2）+ ISessionManager 工厂组装 SqliteSessionStore(insighta.db) + JsonlMessageStore + DefaultSessionDirectoryProvider（正文/目录族协议冻结）；实弹：run PONG 索引落 SQLite、sessions list 对账 count=2、resume 旧会话迁移前 fail-fast（设计预期）；Cli 300 / Agent 632 零回归。desktop sessions list/rename/delete 回归已由元培人工验证通过（2026-12-07 确认，验证类工作无提交痕迹）。P4 后续收尾提交：8dac2ed storage 命名空间重组 + session stores 收入 core、3c5c19e UserId 经 ToolExecutionContext 注入、a6cc76e pi 会话目录改名 pi_sessions |
| P5 | Project 内化 + save_memory project 权威填充 | **已完成（87d3f1c + a8fdf76，即 Memory 项目内化 P5，2026-12-03/04）**：实现强于验收标准——save_memory 去 project 参数、模型零感知 + 宿主经 AgentCreationOptions→ToolExecutionContext 注入，不一致来源被结构性消除（原验收项「不一致覆盖提示」不再需要）；「记忆写入 project 字段一致」由 ApplyProfile 继承修复（M1）+ 回归测试锁定；「search_memory 行为零变化」由实弹三链路验证覆盖（新会话命中 score 0.89）。详见 AGENTS.md「Memory 项目内化 P5」节与 memory-system-design.md §16 |

P1-P4 串行；P5 依赖 P4，可与 P3/P4 并行设计。

## 11. 风险清单

- **R1** SQLite 不可 grep 不可手工修——缓解：.migrated 归档 + db 备份习惯文档明示；目录重建索引列为灾难恢复手册条目（非代码）。
- **R2** 多进程写并发 busy 冲突——缓解：WAL + 显式 busy_timeout（不用 Cache=Shared，§4.1）。
- **R3** SessionRecord 新增字段时 jsonl 与 db 漂移——缓解：P4 后 db 为单一事实源，jsonl 只归档。
- **R4** save_memory 覆盖 LLM 自填 project 打断既有习惯——缓解：tool result 提示 + 无 projectId 场景保持自填。
- **R5**（M3 教训）时间戳/序列化口径在 db 边界与输出投影间的转换失真——缓解：投影字段（messageCount / thinkingLevel）加忠实回读测试。
