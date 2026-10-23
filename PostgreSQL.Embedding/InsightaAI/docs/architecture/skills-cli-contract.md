# Skills 数据契约与 `.agents` 路径迁移（CLI 侧）

- 状态：**S1 规划定稿**（2026-10-23 与元培逐项拍板），未实施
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
- 本阶段 desktop 不消费 `install` / `uninstall`（D2），其重名交互缺陷的修复随 enabled 阶段一并考虑（届时桌面侧预检 + 确认框 + `--force` 方案已在 desktop 侧文档备查）

### 4.3 未来契约预告（不在本阶段实施）

- `skills enable/disable <name>`（无 scope 参数）+ `list --json` 聚合输出 `enabled` 字段（join §6.1 状态文件）
- 届时需先拍板 §6.2 同名优先级

## 5. 实施清单（CLI 侧）

| # | 改动 | 位置 | 验收 |
|---|---|---|---|
| 1 | `ProjectSkillsDir` → `<cwd>/.agents/skills` | `CliConfig.cs:284` | list/install（命令行手动）落盘新路径 |
| 2 | MCP 路径迁移 + 文件名 `mcp.json`（全局 `~/.agents/mcp.json`、项目 `<cwd>/.agents/mcp.json`） | `RunApplication.cs:632-633`、`ChatApplication.cs:666-672`、`McpCommand.cs:17-25` | `mcp list` 读到迁移后文件；`mcp add --scope project` 落盘新路径；内核加载读新路径 |
| 3 | 技能就近原则：注册顺序对调（项目先、全局后） | `ChatApplication.cs` / `RunApplication.cs` 的 `CreateSkillRegistry` | 同名双 scope 时项目副本生效（元数据缓存与激活均项目优先） |
| 4 | `skills list --json` 条目补 `path` | `SkillMetadata` 增 `DirectoryPath`；`LocalSkillProvider.ListSkillsAsync` 填充；`SkillsCommand` JSON 组装透传 | 实弹 list 输出含技能目录绝对路径（name ≠ 目录名时 path 仍为真实目录） |
| 5 | 失败路径 exit code 修复 | `SkillsCommand.cs`：`InstallSkillAsync`/`UninstallSkillAsync` 改 `Task<int>`（对齐 `ConfigCommand.ExecAsync` 先例），校验失败 return 1 | 缺 SKILL.md / 坏 frontmatter / not found 时 exit = 1 |

估时：CLI 侧合计 1.5~2 人日。

## 6. 存档（延后启用，防止设计丢失）

### 6.1 enabled 状态文件 schema（延后至下一阶段）

```jsonc
// ~/.agents/skill-state.json —— 用户级唯一文件，不按 scope 维护
{
  "version": 1,
  "disabledSkills": ["web-design-guidelines"]   // 缺席 = 启用（默认 true 语义以缺席成立）
}
```

- key 用 **frontmatter `name`**（内核 `SkillRegistry` 全链路 name 唯一键、同名先到先得；skills.sh / vercel lockfile 同以 name 为标识）
- 不用绝对路径（跨机器失效、含 PII）；不用 scope+name 复合键（同名分别禁用无真实场景，且内核同名仅一个生效实例）
- `skills enable/disable <name>`：enable = 移除、disable = 追加（幂等），均不触碰 SKILL.md
- 健壮性：文件损坏视为空列表（全启用）+ 日志警告，不 block 启动
- 演进口：`version` 字段；未来 per-project 需求升 v2 加 `projects` 维度
- desktop UI 约束（届时）：平铺列表（禁按 scope 分组），防同名双条目出现"两个 toggle 控制同一状态"的联动 bug

### 6.2 同名优先级（已拍板，随本次迁移落地）

就近原则：项目级先注册、全局后注册，同名时项目生效（§2.4、实施清单 #3）。`list --json` 为原始扫描输出（两 scope 各列各的，不去重、不标注生效者）；生效判定以内核注册顺序为准。desktop 只读平铺展示两条属预期行为。

### 6.3 MCP S2 前置缺口（未排期，与 skills 无关但同期记录）

| 缺口 | 细节 |
|---|---|
| http 传输 url 丢失 | `mcp add` 的 `Endpoint` 仅在 sse 分支赋值，`--transport http --url` 静默丢 url |
| 缺参数 | 无 `--env`、`--header`（现有 luckin/amap 配置 CLI 无法重建） |
| 重名交互 | 同 §2.5 Confirm 崩溃问题 |
| 无 update 语义 | 只有 add/remove，桌面"编辑"需 CLI 补 `set` 或 `--force` |
| 密钥显示 | `mcp list --json` 含明文 header/env，桌面读路径需掩码投影（对齐 provider `apiKeySet` 模式） |
