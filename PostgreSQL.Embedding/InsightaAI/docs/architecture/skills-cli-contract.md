# Skills 数据契约与 `.agents` 路径迁移（CLI 侧）

- 状态：**S1 已实施**（2026-10-26 核对代码落地：`.agents` 路径迁移、条目级 `path`、exit code 修复、就近原则注册顺序均在）；**enabled（S2）已实施**（2026-10-26：per-scope skill-state.json + `enable/disable --scope` + 内核过滤，冒烟通过，见 §4.3/§6.1）
- 消费侧文档：Agent.Desktop 仓库 `docs/insighta-skills-settings.md`（协议、IPC、UI 交互逻辑）
- 实弹依据：2026-10-23 `skills list / install / uninstall` 全流程实测（本机 Windows）

## 1. 背景

desktop S1 要把技能选项卡的数据源从 pi 运行时切到 Insighta CLI。同期生态调研（vercel-labs/skills、skills.sh 榜单 147 万+ 安装量）确认：`.agents/skills` 已是跨工具开放约定，`npx skills add` 等第三方工具安装的技能与本仓库路径天然互通。CLI 侧需要的配合是：**项目级路径对齐开放约定** + **list 契约补齐 desktop 所需字段**。第一阶段 desktop 只读消费，不做安装/启停（决策见 §3）。

## 2. 现状

### 2.1 路径盘点

| 对象 | 现路径 | 目标路径 | 代码位置 |
|---|---|---|---|
| 全局 skills | `~/.agents/skills` | **不动**（已对齐开放约定） | `CliConfig.cs:276` |
| 项目 skills | `<cwd>/.insighta/.skills` | `<cwd>/.agents/skills` | `CliConfig.cs:284`（迁） |
| 全局 MCP | `~/.agents/mcp-servers.json` | **不动** | `RunApplication.cs:632`、`McpCommand.cs:17` |
| 项目 MCP | `<cwd>/.insighta/mcp-servers.json` | `<cwd>/.agents/mcp-servers.json` | `RunApplication.cs:633`、`McpCommand.cs:22`（迁） |

**边界（防误读）**：`~/.insighta/` 下的 `auth.json`、`config.json`、`sessions/` 属身份与运行时域，**不迁移**。本次只动 skills 与 mcp-servers 两类路径，且只动"项目级"两个。

### 2.2 SKILL.md 格式约束

- frontmatter 必需：`name`、`description`（缺任一 → 拒绝加载/安装，报 "Could not parse SKILL.md"）
- 可选：`allowed-tools`（hyphenated YAML，字符串或列表均收）。**键名必须 kebab-case**：camelCase 写法（`allowedTools:`）会被命名约定匹配静默忽略、解析为 null，不报错（2026-10-23 实弹踩坑：daily-note 初版用 camelCase，`skills list --json` 中 allowedTools 为 null，改 kebab-case 后数组正常）
- 解析用 `IgnoreUnmatchedProperties`：生态 skill 携带的额外字段（license、compatibility 等）不报错，向前兼容开放约定

### 2.3 安装语义（现状保留，S1 起不进桌面链路）

- 整目录 **copy**（非 symlink），装完与源目录无关联、无更新通道
- 目标目录名取 **frontmatter `name`**，不是源文件夹名；目录名一致性校验推迟到 `LoadSkillAsync`（要求 name == 目录名，不等则加载返回 null）
- 覆盖安装走 `AnsiConsole.Confirm` 交互确认，**无备份、直接删除旧目录**

### 2.4 内核加载链

```
ChatApplication.cs:596-602 / RunApplication.cs:622-624（注册顺序）
  LocalSkillProvider(GlobalSkillsDir)   ← 全局先
  LocalSkillProvider(ProjectSkillsDir)  ← 项目后
        ▼
SkillRegistry（ConcurrentDictionary<string, ISkill>，键 = name）
  ListAllSkillsAsync：_metadataCache.TryAdd(name) → 同名时先注册者占位
  ActivateAsync：按注册顺序 LoadSkillAsync → 同名时全局生效、项目副本静默抑制
```

同名行为现状：**全局优先，项目副本无声失效**（不报错、无日志）。**已拍板改为就近原则（项目优先覆盖全局）**，随本次迁移一并落地（D7）：注册顺序对调为项目先、全局后，`SkillRegistry` 的先到先得语义随之使项目副本生效。

### 2.5 已知缺陷（2026-10-23 实测确认）

| 缺陷 | 细节 | S1 处置 |
|---|---|---|
| 失败路径 exit code = 0 | "SKILL.md 不存在"、frontmatter 解析失败均 stderr 报错但 exit 0，违反 kernel-swap-design"变更类命令以 exit code + stderr 为结果信号"契约 | **修复**（D5） |
| 重名安装非交互崩溃 | `AnsiConsole.Confirm` 在 stdin 非交互时抛未处理异常，进程崩溃 | **不修**（install 不进桌面链路，D2） |
| list --json 无 per-skill path | 条目仅 name/description/allowedTools | **补齐**（D3） |

## 3. 已定决策（元培拍板，不再议）

| # | 决策 | 理由摘要 |
|---|---|---|
| D1 | 路径迁移 `.insighta` → `.agents`（skills + MCP；MCP 文件名统一改 `mcp.json` 对齐主流，见 §2.1 表） | `.agents` 是生态开放约定，双向互通；全局 skills 路径已对齐不动 |
| D2 | **第一阶段不做安装**：技能安装交给生态工具（`npx skills` 等），Insighta 只读消费；`skills install/uninstall` 保留在 CLI 但不进桌面链路 | 生态安装已成熟且路径互通后装即所得；自建安装器是重复造轮子，连带砍掉目录选择/重名确认/覆盖护栏整块成本 |
| D3 | `skills list --json` 条目补 `path`（技能目录绝对路径） | desktop 展示与"打开所在文件夹"所需；从 scope 根目录 + name 推导会耦合目录布局约定（frontmatter name ≠ 目录名时会拼错） |
| D4 | **enabled 启用/禁用整体延后**；schema 设计存档（§6.1） | 痛点低频（犹豫态管理，正确动作多半是删除）；同名冲突使 toggle 交互复杂度陡增；方案已完备、重启成本≈0 |
| D5 | 修复失败路径 exit code（§2.5 第一行） | 恢复"exit code + stderr"契约，desktop 才能纯净依赖 |
| D6 | 存量数据迁移由用户自行完成，CLI 不做自动迁移 | 简化；用户（元培）自己迁 |
| D7 | **同名优先级采用就近原则**：项目级先注册、全局后注册，同名时项目生效 | 元培 2026-10-23 拍板，对齐 npm/VS Code 等生态就近覆盖惯例；随本次迁移落地（§2.4） |

## 4. 数据契约（desktop 消费面）

### 4.1 `skills list --json`（本阶段唯一消费接口）

顶层为**平铺数组**，每个 scope 一个元素：

```jsonc
// 现状
[
  {
    "scope": "global",
    "path": "C:\\Users\\<user>\\.agents\\skills",   // scope 根目录
    "skills": [
      { "name": "agently-mail", "description": "…", "allowedTools": null }
    ]
  },
  {
    "scope": "project",
    "path": "<cwd>\\.agents\\skills",               // D1 迁移后
    "skills": [ /* … */ ]
  }
]

// D3 迁移后目标形态：skills[] 条目新增 path（技能目录绝对路径）；allowedTools 归一化为数组
{ "name": "web-design-guidelines", "description": "…", "allowedTools": ["Read", "Bash"], "path": "C:\\Users\\<user>\\.agents\\skills\\web-design-guidelines" }
```

约定：

- `path`（scope 级）：扫描根目录；`path`（条目级，D3 新增）：单个技能目录绝对路径
- `allowedTools`：null（未声明）或工具名数组；frontmatter 的标量写法（空格分隔 `allowed-tools: Read Grep`——agentskills.io 规范形态；逗号分隔 `allowed-tools: Read, Grep`——Claude Code 生态形态，空白与逗号均作分隔符）与 YAML 列表写法（元素内可携带逗号粘连的多个工具名）均归一化为数组，desktop 拿到即用无需再切分；`Bash(git:*)` 等参数语法不含分隔符不受影响（2026-10-23 对齐 agentskills.io 规范与 Claude Code 生态双兼容）
- 项目 scope 元素的 `path` 随 CLI 进程 cwd 变化（desktop spawn 时显式设定 cwd，见消费侧文档 §4.3）
- 目录不存在时对应 scope 元素 `skills: []`（不报错）；命令整体失败（异常）按 §4.2 信号

### 4.2 变更类命令信号约定（D5 修复后承诺）

- exit code：0 = 成功；非 0 = 失败
- stderr：人类可读错误原文（中/英文），desktop 原样透传展示
- 本阶段 desktop 不消费 `install` / `uninstall`（D2），其重名交互缺陷的修复**2026-10-26 拍板不随 enabled 阶段实施**（桌面不消费 install，扩面无必要；届时桌面侧预检 + 确认框 + `--force` 方案已在 desktop 侧文档备查）

### 4.3 S2 契约（enabled，已实施 2026-10-26）

- `skills enable/disable <name> --scope <global|project>`（缺省 global，对齐 `mcp add` 先例；桌面侧一律显式传 scope）
  - **修正原预告**：原"无 scope 参数"作废——状态文件 per-scope（§6.1 修订版），同名双 scope 时必须明确操作对象
- `list --json` 条目补 `enabled: boolean`（join 同 scope 状态文件；**禁用条目照常输出**，否则无法重新启用）
- §6.2 同名优先级已拍板落地（就近原则），不再是前置项

## 5. 实施清单（CLI 侧）

| # | 改动 | 位置 | 验收 |
|---|---|---|---|
| 1 | `ProjectSkillsDir` → `<cwd>/.agents/skills` | `CliConfig.cs:284` | list/install（命令行手动）落盘新路径 |
| 2 | MCP 路径迁移 + 文件名 `mcp.json`（全局 `~/.agents/mcp.json`、项目 `<cwd>/.agents/mcp.json`） | `RunApplication.cs:632-633`、`ChatApplication.cs:666-672`、`McpCommand.cs:17-25` | `mcp list` 读到迁移后文件；`mcp add --scope project` 落盘新路径；内核加载读新路径 |
| 3 | 技能就近原则：注册顺序对调（项目先、全局后） | `ChatApplication.cs` / `RunApplication.cs` 的 `CreateSkillRegistry` | 同名双 scope 时项目副本生效（元数据缓存与激活均项目优先） |
| 4 | `skills list --json` 条目补 `path` | `SkillMetadata` 增 `DirectoryPath`；`LocalSkillProvider.ListSkillsAsync` 填充；`SkillsCommand` JSON 组装透传 | 实弹 list 输出含技能目录绝对路径（name ≠ 目录名时 path 仍为真实目录） |
| 5 | 失败路径 exit code 修复 | `SkillsCommand.cs`：`InstallSkillAsync`/`UninstallSkillAsync` 改 `Task<int>`（对齐 `ConfigCommand.ExecAsync` 先例），校验失败 return 1 | 缺 SKILL.md / 坏 frontmatter / not found 时 exit = 1 |

估时：CLI 侧合计 1.5~2 人日。

## 6. enabled 设计（S2，已实施 2026-10-26；原"用户级唯一文件"方案作废）

### 6.1 enabled 状态文件 schema（per-scope 双文件）

```jsonc
// 全局 ~/.agents/skill-state.json + 项目 <cwd>/.agents/skill-state.json —— per-scope 各一份，与同 scope 的 mcp.json 平级
{
  "version": 1,
  "disabledSkills": ["web-design-guidelines"]   // 缺席 = 启用（默认 true 语义以缺席成立）
}
```

- **位置定 `.agents/` 根，不放 `skills/` 目录内**（2026-10-26 与元培确认）：`skills/` 是开放约定的"一目录一技能"布局，散文件可能被生态工具当坏技能告警；且 `skills/` 内容由生态工具写入（`npx skills add` 等）、state 文件由 Insighta 独占读写，职责分离
- **per-scope 双文件替代原 name 级单文件**（2026-10-26 与元培评估拍板）：desktop 双条目各自持有开关（免去重强约束）、`LocalSkillProvider` 读同目录 state 文件即过滤、与 MCP per-scope enabled 形态对称
- key 用 **frontmatter `name`**（内核 `SkillRegistry` 全链路 name 唯一键、同名先到先得；skills.sh / vercel lockfile 同以 name 为标识）；不用绝对路径（跨机器失效、含 PII）
- `skills enable/disable <name> --scope`（§4.3）：enable = 移除、disable = 追加（幂等），均不触碰 SKILL.md
- **同名双 scope 已知行为**（2026-10-26 拍板：不做联动/去重特殊处理）：两副本各有开关，禁用单副本 = 回落另一 scope 副本（就近原则项目优先），技能可能仍生效；真遇到使用困惑再迭代
- 内核过滤收口：`LocalSkillProvider` 读同目录 state 文件剔除 disabled（对齐 `JsonMcpServerProvider` 剔除先例），不进 `available-skills` 提示词、`LoadSkillAsync` 拒绝；与 `skills list --json` 解耦——list 输出含 disabled 条目 + `enabled` 字段
- 健壮性：文件损坏视为空列表（全启用）+ 日志警告，不 block 启动；写走 temp + `File.Move` 原子替换（对齐 mcp 契约 §4.3）
- 演进口：`version` 字段保留，未来需求升 v2
- **gitignore 指引**：项目级 `<cwd>/.agents/skill-state.json` 属个人/机器偏好，建议加入 .gitignore，防团队成员禁用状态互相污染（含个人配置的 mcp.json 同理）

### 6.2 同名优先级（已拍板，随本次迁移落地）

就近原则：项目级先注册、全局后注册，同名时项目生效（§2.4、实施清单 #3）。`list --json` 为原始扫描输出（两 scope 各列各的，不去重、不标注生效者）；生效判定以内核注册顺序为准。desktop 只读平铺展示两条属预期行为。

