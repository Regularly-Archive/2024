# CLI inbox 命令面提案（单页备料，待元培拍板）

> **已升级为正式设计文档**：`docs/architecture/inbox-cli-command-design.md`（本文档保留为决策过程存档——双方原始分歧与收敛记录只在本文；结论以正式文档为准，本文不再更新）。
> 产出方式：实现侧（InsightaAI 主会话）与使用侧（f95284a304c1）空档期互换后合并，2026-12-29。
> 状态：**准备性材料，未落地未提交**。四权衡点已双方收敛；--from-me 经元培点破缺陷后撤下，回执感知改由 show 状态展示承接。待拍板四项见文末。
> 背景：inbox 协议已集中化（InboxFileName 单一事实源，3fc1c41），`session_send --active` 命令面是 AGENTS.md 记录的正式遗留项。

## 命令面 v1（五命令）

### 1. `insighta inbox send --session <targetId> [--active] (--text <msg> | --ref <file>)`
- 缺省 **passive**（安全默认：不唤醒）。
- `--active`：投递后 spawn `insighta run --session <target>` 尝试唤醒；目标会话锁被占用即报 **busy**（信照投、躺队列）。输出：envelopeId / delivery 形态 / 唤醒结果（spawned | busy）。
- 实证依据：2026-12-29 三轮跨会话协同全靠 active 真唤醒（12:10 发 → 12:16 回）；busy 报告是发送方的关键决策输入（知道"没唤醒只是排队"，避免干等）。

### 2. `insighta inbox list [--all | --session <id>] [--status pending|done|failed|dead|all] [--from <sessionId>] [--json]`
- 默认 **--all** 全局视角（单用户本机无隐私边界；今天发现 4 封死信靠的就是全局视角），`--session` 收窄。
- 默认输出 pending 优先 + 摘要行：envelopeId / from / delivery / status / createdAt / 摘要。
- ~~`--from-me`~~：**元培点破设计缺陷已撤**——CLI 子命令进程没有"我是谁"锚点（人类敲命令时 me 无指代；模型经 bash 敲时命令行无会话上下文，whereami 是 Agent 工具不进 bash 环境），按发送者过滤在命令面上立不住。处置两选项待拍板：降级为显式 `--from <sessionId>`（模型侧 whereami 查 id 后传参）或砍掉。
- `--json`：宿主投影，沿 `sessions list --json` 先例。

### 3. `insighta inbox show <envelopeId>`
- 单封详情含正文 + **消费状态展示**（pending / done 时间 / failed / dead）。
- **回执感知的正确钥匙是 envelopeId，不是发送者身份**：session_send 返回自带 id（实测返回 {id, target, delivery}），发送方天然持有钥匙；InboxFileName 以 ULID 为主键，全盘按 id 定位文件即可，无需"我是谁"。

### 4. `insighta inbox reply <envelopeId> [--active] (--text <msg> | --ref <file>)`
- 自动交换 from/target + 携带 contextId/replyTo 链；与 send 共享投递逻辑，实现薄。今天手动拼 replyTo 是使用侧最痛点，入第一版。

### 5. `insighta inbox gc [--session <id>] [--dry-run] [--verbose] [--stale <days>]`
- 手动墓碑收缩 + 统计输出（日常自动 GC 已有；CLI 版为运维/验证）。`--verbose` 替代调试向 dump。
- `--stale <days>`：超期 pending 报备（死信运维出口）。**归档/删除策略与默认天数待拍板**，命令面先留口。

### 横切约定
- `--ref` 读文件**必须剥 UTF-8 BOM**（write_file 产物带 BOM 是本机已知坑，有 BOM 致 JSON 解析失败的历史事故）。
- 不做 inspect 子命令：磁盘即协议（六槽位可直接读），可调试性是既有设计优点。

## 四权衡点收敛记录

| 点 | 实现侧 | 使用侧 | 收敛结论 |
|---|---|---|---|
| a. `--active` 唤醒语义 | spawn 尝试 + busy 报告 | 同（真唤醒实证） | spawn 尝试 + busy 报告 |
| b. list 默认作用域 | 必选 `--session`（保守） | `--all` 默认（死信排查实证） | **--all 默认** + `--session` 收窄 |
| c. reply 是否入第一版 | 倾向入、顾虑膨胀 | 入 | 入 |
| d. inspect 子命令 | 不做 | 同意 | 不做 |

## 待元培拍板

1. **第一版范围**：五命令 + 补充需求（--stale 留口 / BOM 剥除）是否照单全收。
2. **gc --stale 策略**：超期 pending 处置——仅报备 / 归档 / 直接删除；默认天数（建议 7）。
3. **--from-me 处置**：降级为显式 `--from <sessionId>` 可选参数，或直接砍掉（回执感知由 `show <envelopeId>` 状态展示承接）。
4. **实施排期**：拍板后开新分支实施（协议层零改动，纯命令面 + 复用 HandoffInbox 公共 API）。
