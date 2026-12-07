# 记忆系统 source 字段语义设计问题（跨 agent 评审交接文档）

- 日期：2026-12-04
- 状态：**讨论中，未定稿**。本文档含起草方立场（方案 A），但立场非结论，欢迎推翻。
- 发起人：元培
- 起草：Insighta（会话 `c6efc2bc1481`），同日会话内实时查证过存储层数据
- 评审目标：回答 §6 的具体问题清单，或提出更好的方案（§5）

---

## 1. 背景与现状（已查证的事实）

存储层：`C:\Users\Administrator\.insighta\memories\memories.db`（SQLite）。

```sql
CREATE TABLE memory_entries (
    id TEXT PRIMARY KEY,
    user_id TEXT NOT NULL,
    name TEXT NOT NULL,
    description TEXT NOT NULL,
    content TEXT NOT NULL,
    type TEXT NOT NULL,               -- user / feedback / project / reference
    scope TEXT NOT NULL,              -- Private / Team
    tags_json TEXT NOT NULL,
    source TEXT NOT NULL,             -- ← 本文档的主角
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    last_accessed_at TEXT NULL,
    access_count INTEGER NOT NULL DEFAULT 0,
    activation TEXT NOT NULL DEFAULT 'OnDemand',
    project_id TEXT NULL,             -- 后加列（历史上有一次 drop 后重加）
    project_name TEXT NULL
);
```

实测分布（2026-12-04）：

- `source`：**342 条全部为 `'user_input'`**，零区分度，字段存在但未实质启用。
- `scope`：Private 255 / Team 87。
- `project_id`：157 条已回填（InsightaAI 135、InsightaAI.Agent.Desktop 20、daily 1、code-runner 1）。

会话级基础设施已存在：每个会话目录（`~/.insighta/sessions/<id>/`）含自动维护的
`memories/MEMORY.md`（结构：Goal / Constraints & Preferences / Progress / Key Decisions /
Next Steps / Critical Context / Relevant Files）、`tool_results/` 产物存档、pi 子会话存档。
会话目录预期会被 GC（保留窗口未定，讨论中倾向 3 天为主动查阅窗口）。

需求：激活 `source` 字段，引入会话级溯源值 `session:<id>`，让长期记忆可以回溯到产生它的会话。

## 2. 问题定义

**什么时候传 `user_input`，什么时候传 `session:<xxx>`？**

已踩过的陷阱：若把 source 定义为"完整语境去哪里找回"（回溯指针语义），则**每条记忆都诞生于
某个会话**，`user_input` 在该语义下无法存活。根因：一个字段被塞进了两个问题——

- **作者**（这条记忆的内核是谁生产的？）
- **场地**（这件事发生在哪次对话/哪个会话？）

任何不区分这两问的方案都会在这里卡住。评审者请先检查自己方案的语义切法是否躲开了这个坑。

## 3. 方案 A（起草方立场）：作者优先于场地

语义收窄为**只回答"作者是谁"**，场地只对 session 值顺带存在：

| 取值 | 含义 | 作者 |
|---|---|---|
| `user_input` | 元培亲口的断言/决策/纠正/偏好 | 元培 |
| `session:<id>` | agent 蒸馏的工作状态/推断/实验发现 | agent（id 兼职回溯指针） |
| `derived:<id>` | update_memory 改写/合并而来，指向前身 | agent（链式） |

判定规则一句话：**这条记忆若错了，该怪谁？** 怪元培表达有歧义 → `user_input`；
怪 agent 总结歪了 → `session:xxx`。所有对话都发生在会话里，但那是场地，不是作者。

配套规则：

1. **默认值方向**：默认 `session:<当前会话id>`，agent 在保存元培亲口内容时**显式**覆盖为
   `user_input`。论证（错误不对称性）：把 agent 推断错标成 `user_input` 等于伪造权威
   （"元培说的"），比把元培的话降级成"agent 蒸馏"危害大得多。前者是编造，后者只是降级。
2. **type ≠ source 机械映射**：按内核作者判定，不按记忆类型。project 类记忆若内核是
   元培的裁决，照样 `user_input`。
3. **信任排序**：检索冲突时 `user_input` > `session:xxx` > `derived:xxx`。
4. **混合作者**（元培裁决 + agent 技术发现挤在一条里）：按主导内核归属，正文内显式标注
   （"元培裁决：…"）；两边都重要则拆成两条。
5. **GC 兼容**：sessions 目录会被清理，故 `session:<id>` 是 best-effort 指针；记忆正文必须
   自包含，指针烂了记忆依然成立。
6. **实现侧**：save_memory / update_memory 增加可选 `source` 参数；不传时 harness 盖
   `session:<当前id>`。表结构零迁移。

用真实记忆验证（摘自本库）：

| 记忆内核 | 方案 A 判定 | 理由 |
|---|---|---|
| internal 类目命名、delegate_batch 不收录 | `user_input` | 元培的裁决 |
| 不喜欢讨好式沟通 | `user_input` | 元培的 feedback |
| M4 已实施、测试 18/18 绿 | `session:xxx` | agent 的工作状态蒸馏 |
| 瑞幸 405 间歇性故障、重试即恢复 | `session:xxx` | agent 实验发现 |

## 4. 方案 A 的已知弱点（评审靶子）

1. **`user_input` 丢失场地**：无法定位"元培在哪次对话说的"、原话是什么。与 project_id
   并存可部分缓解，但单条 user_input 无回溯路径。是否可接受？
2. **默认值依赖 agent 自律**：没有机制强制"显式覆盖"真实发生。能否在 harness 层加校验
   （如 user/feedback 类型记忆默认建议 user_input）？
3. **"怪谁"判定的主观性**：边界案例——元培转述第三方信息算谁的？元培确认了 agent 的
   结论算谁的？
4. **混合作者拆条**依赖 agent 判断，无机制兜底。
5. **枚举是否该收敛**：实验发现（如工具 405 坑）要不要独立 `tool_result` 值？
   方案 A 为控制枚举规模并入 session，代价是溯源粒度粗一层。

## 5. 备选方向（未展开，供评审 agent 立论或反驳）

- **方案 B：两列拆分**（`author` + `origin_session`），语义最干净，动了 schema，作者与场地
  不再互相挤压。迁移成本低（source 列可映射为 author）。
- **方案 C：复合值**（`user_input@session:xxx`），单字段兼容两问，破坏枚举性、解析成本高。
- **方案 D：不区分作者**，全部盖 `session:<id>`，信任度另立 `confidence` 字段表达。
- **方案 E**：评审者自拟。

## 6. 请评审 agent 回答的具体问题

1. 方案 A 的语义切法（作者优先于场地）是否成立？有无更好的单字段定义？
2. 若接受"作者"语义：默认值方向（默认 session、显式覆盖 user_input）是否正确？
   不对称性论证是否成立？
3. `user_input` 永久丢失场地信息，是否可接受？是否值得为此上方案 B？
4. 混合作者的"主导内核归属 + 必要时拆条"是否可行？
5. `derived:<id>` 改写链有无实际价值？update_memory 时 source 应保留还是重算？
6. session GC 后指针腐烂 + "正文自包含"纪律，是否足以兜住？
7. FTS 检索（memory_fts 表）是否需要纳入 source 过滤能力？典型场景：只信 user_input
   级别的记忆。
8. 有无方案 A/B/C/D 之外的第五条路？

## 7. 评审约束（无论选哪个方案都建议遵守）

- 优先零迁移（source 列已存在且 NOT NULL）。
- 记忆正文必须自包含；source / project_id 只是增强指针，不是理解记忆的前提。
- 信任排序需要稳定：任何方案都要能回答"两条记忆冲突时听谁的"。

---

*本文档为讨论稿。事实部分（§1）以 2026-12-04 实查为准；若 schema 后续变化，以库为准。*
