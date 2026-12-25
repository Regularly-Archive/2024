# Agent 安全增强设计（DenyList 与敏感文件保护）

> 创建：2026-08-07，由元培与 Insighta 讨论产出；Phase 1 DenyList 已于 2026-08-17 实现。

## 1. 背景与目标

Agent 可以执行 Shell 命令、读写文件、搜索内容，当前缺少用户可配置的安全防线。本设计目标是：

1. **危险操作拒绝**：为 `AgentConfig` 添加 `DenyList`，拒绝 `rm -rf`、`Remove-Item` 等危险操作，用户可自定义规则。
2. **敏感文件保护**：`.env`、配置文件、`.ssh` 私钥等可能含机密，不应被 Agent 直接读取。

### 非目标（第一版）

- 不追求对 `bash` 任意命令的完全约束（在"本地任意命令执行"前提下无法做到，见威胁模型）。
- 不引入 Docker / 沙箱执行器（独立大工程，见 L4）。
- 不设计交互式"放行"流程（见拦截语义）。

## 2. 现状盘点

### 已有安全机制

| 机制 | 位置 | 说明 |
|------|------|------|
| `BashTool.IsDangerousCommand()` | `src/InsightaAI.Agent/Tools/BuiltIn/BashTool.cs:139` | 硬编码危险命令列表（`rm -rf /`、`mkfs`、`dd if=`、fork bomb 等），substring 匹配，工具内部拦截 |
| `ToolPermissionHook` | `src/InsightaAI.Agent.Cli/Hooks/ToolPermissionHook.cs` | CLI 层交互式确认（bash / write_file / read_file / edit_file / web_fetch），Allow / AllowAlways / Reject |
| `MemoryManager.ContainsSensitiveData()` | `src/InsightaAI.Agent/Memory/MemoryManager.cs:430` | 仅在保存记忆时过滤 API key / 密码，不阻止读取 |

### 两个需求的现状缺口

**① DenyList（危险操作）**
- 现有 `IsDangerousCommand` 写死在 BashTool 内，**无法用户自定义**。
- 只覆盖 bash，不覆盖 FileWrite / FileEdit 等破坏性操作。
- 属于工具内部逻辑，Agent 内核与配置层不可感知。

**② 敏感文件保护 —— 完全没有**
- `read_file` / `grep` / `bash` 均可无阻读取任意文件。
- `~/.insighta/config.json`（含 API key）、`.env`、`.ssh/` 私钥均无保护。

## 3. 威胁模型

核心矛盾在于工具的**结构化程度不同**：

| 工具 | 参数形态 | 可拦截性 |
|------|---------|---------|
| `read_file` / `grep` | 显式 `file_path` / `path` 参数 | ✅ 结构化，可精确拦截 |
| `bash` | 任意命令字符串 | ❌ 无法结构化约束 |

`bash` 是"任意代码执行"的逃逸通道：`cat ~/.ssh/id_rsa`、`Get-Content .env`、`type C:\...\config.json` 都能绕过 read_file 的保护。且命令可无限变形（`cat .e*nv`、`$(echo cat) $HOME/.ssh/id_rsa`、base64 编码）——**在"本地任意命令执行"前提下，命令内容检测无法完全拦截**。

因此方案目标界定为：**防止敏感内容进入 LLM 上下文、防止结构化工具直接触碰敏感路径**，而非阻止 bash 执行敏感读取本身。

## 4. 配置链路设计

配置分为两条链路，职责分离：

```
CliConfig (~/.insighta/config.json)      ← 最终配置链路（Load()）
   ↓ AgentFactory.CreateAsync() 映射     ← AgentFactory.cs:45-55
AgentConfig                              ← 数据传播链路（传给 AgentBuilder）
   ↓ AgentBuilder.Build()
Agent → Security/SecurityPolicyHook (IToolHook)   ← 执行前拒绝（与 ToolPermissionHook 同层）
  → Tools/ToolResultProcessor → Security/ISecretRedactor ← 结果脱敏、artifact 与上下文投影
```

- **CliConfig**：最终配置链路，持有 JSON 映射形状（`SecurityConfig`）。
- **AgentConfig**：数据传播链路，是 Agent 内核的数据契约（`DenyRules`），任何宿主（CLI / 其他嵌入方）都能配置。
- 两者结构刻意解耦，Agent 内核不依赖 CLI 模型。
- **Agent/Security/**：集中安全规则模型、执行前策略 Hook 与内容脱敏实现；`ToolResultProcessor` 在 artifact、投影和 ToolEnd 预览前调用 `ISecretRedactor`。

## 5. DenyList 设计

### 5.1 CliConfig（最终配置）

```csharp
[JsonPropertyName("security")]
public SecurityConfig Security { get; set; } = new();

public sealed class SecurityConfig
{
    [JsonPropertyName("deny_list")]
    public List<DenyEntry> DenyList { get; set; } = [];
}

public sealed class DenyEntry
{
    [JsonPropertyName("pattern")] public string Pattern { get; set; } = "";
    [JsonPropertyName("mode")]   public string Mode { get; set; } = "glob"; // exact | glob | regex
}
```

对应 JSON：

```json
{
  "security": {
    "deny_list": [
      { "pattern": "rm -rf /",     "mode": "exact" },
      { "pattern": "shutdown*",    "mode": "glob" },
      { "pattern": "del /s /q c:*","mode": "glob" }
    ]
  }
}
```

### 5.2 AgentConfig（传播模型）

```csharp
public IReadOnlyList<DenyRule>? DenyRules { get; init; }

public sealed record DenyRule(string Pattern, DenyMatchMode Mode);  // exact | glob | regex
```

### 5.3 匹配模式

| 模式 | 说明 | 误伤风险 |
|------|------|---------|
| `exact` | 命令规范化（trim + 小写 + 折叠空白）后整串比较 | 最低 |
| `glob` | `*` 通配符，直观覆盖大部分场景 | 低 |
| `regex` | 显式标注为"危险模式"，进阶用户使用 | 中（用户自担） |

### 5.4 拦截语义：强制拒绝

**DenyList 命中 → 直接拒绝，不提供交互放行。**

理由：
- 职责边界：交互确认是 `ToolPermissionHook` 的职责，DenyList 再叠加会造成语义重叠和双重打扰。
- 语义干净："拒绝列表"是**预先声明**（用户明确列出不想让 Agent 做的事），不是运行时临时决策。
- 避免放行范围/持久化的复杂度爆炸（仅本次、本会话、永久白名单各自都要设计存储）。

被拦截时返回明确错误信息（如"命令命中 DenyList 规则 `rm -rf /`，已拒绝"），反馈给 LLM 调整行为。用户真想执行，就去 `CliConfig` 删除该规则——显式、持久、可审计。

**分层语义：**
```
现有 BashTool 内置高危规则（rm -rf /、mkfs、dd if= 等） → 工具内部强制拒绝
用户 DenyList（CliConfig.security.deny_list）              → 强制拒绝，不可放行
```

这两层少量重叠是有意的纵深防御，而非重复配置：`IsDangerousCommand()` 是不可配置的工具级最后防线，在未注册 `SecurityPolicyHook` 的其他 Agent 宿主中仍然有效；它采用子串匹配，也能识别链式命令中的极端危险片段。DenyList 则是用户或项目的可配置策略，按完整 bash `command` 匹配，适合关机、特定目录删除或业务限制。

Phase 1 不把内置高危规则迁移为默认 DenyList，避免用户误以为删除配置即可解除框架级保护，也避免无配置时扩大现有拦截面。用户可按项目需要显式配置 DenyList；无论是否已经选择过 Allow always，`SecurityPolicyHook` 都会继续执行，规则不可绕过。

若未来需要"软拒绝"，可单独加 `deny_list_mode: "block" | "confirm"` 开关，默认 `block`。第一版不加。

### 5.5 Phase 1 验证结论与边界（2026-08-17）

真实 CLI 验证确认以下行为：

| 场景 | 结论 | 原因 |
|------|------|------|
| `bcdedit /enum` 命中 `bcdedit *` | 已拒绝 | glob 对规范化后的整条命令锚定匹配 |
| 大小写、多空格或 tab 变体 | 已拒绝 | 匹配前会 trim、转小写并折叠空白 |
| 已选择 Allow always 后命中规则 | 已拒绝 | `SecurityPolicyHook` 始终在 Allow always 后继续评估 |
| `echo hi; bcdedit /enum` | 可绕过用户 DenyList | glob/exact 对整条命令匹配，不解析 shell 链式语法 |
| `$(...)`、`bash -c`、参数插入、注释 | 可绕过部分用户 DenyList | 不解析 shell / PowerShell 语法树，命令可任意变形 |
| `read_file` / `grep` 读取敏感文件 | 不属于 Phase 1 | `SecurityPolicyHook` 当前只作用于 `bash`；交互确认仍是 CLI 的临时兜底 |

这不是 Phase 1 的实现缺陷：DenyList 的定位是防止 Agent 误操作，而不是在本地任意命令执行前提下抵御恶意或刻意绕过的 Agent。内置 `BashTool.IsDangerousCommand()` 仍可能拦截包含其已知危险片段的链式命令，但不能覆盖用户自定义规则，例如 `bcdedit *`。

后续优先级：先实施 Phase 2 的 L1（结构化敏感路径拦截）与 L3（敏感输出打码），防止机密进入 LLM 上下文；链式命令拆分检测暂缓。原因是 PowerShell 与 Bash 的引号、管道、子表达式语义复杂，按 `;`、`&&`、`|` 简单切分会误判并造成虚假的安全保证。

## 6. 敏感文件保护：纵深防御分层

```
L1 结构化工具层（可靠）    read_file/grep/write_file 按 file_path 精确拦截敏感路径
L2 bash 命令内容启发式     检测明显敏感路径引用（只拦"明显"，承认拦不住"恶意"）
L3 bash 输出检测+打码      执行后扫 stdout，命中私钥头/AK 模式/KEY=value → 打码再给 LLM
L4 最小权限执行（根治）    IShellExecutor 换 Docker/受限用户，bash 根本碰不到敏感文件
```

各层能力评估：

- **L1**：可靠。`read_file` / `grep` 有显式路径参数，`SecurityPolicyHook` 按路径规则精确拦截——DenyList 对结构化工具真正有效。需要解析 `arguments` JSON 中的 `file_path` / `path` 参数。
- **L2**：启发式。只能拦 `cat ~/.ssh`、`Get-Content C:\Windows\...` 这类直白写法，**拦不住变形命令**（接受的事实）。
- **L3**：兜底有价值。`IToolHook.OnAfterExecutionAsync`（`Hooks/IToolHook.cs:32`）能拿到 `ToolResult`，命中敏感模式则替换为 `[REDACTED]` 再交给 LLM——**防止敏感数据进入上下文**。命令已执行，但 LLM 拿不到内容，达成"Agent 拿不到机密"的核心目的。
- **L4**：根治。`IShellExecutor`（`Abstractions/IShellExecutor.cs:5`）已是抽象，`LocalShellExecutor` 只是本地实现——可扩展 Docker/沙箱执行器，敏感文件物理上不可达。独立大工程，建议单独立项。

**推荐第一版范围：L1 + L3**（L1 精确拦截结构化工具，L3 兜底防上下文泄漏）；L2 只做最直白检测；L4 单独立项。

## 7. 落地顺序与工作量

### Phase 1：DenyList（危险命令拦截）
- [x] `AgentConfig` 加 `DenyRules` 字段
- [x] `CliConfig.SecurityConfig.DenyList` + JSON 映射
- [x] `SecurityPolicyHook`（`IToolHook`）实现 exact/glob/regex 匹配
- [x] Phase 1 仅作用于 bash，并从结构化参数提取 `command` 后匹配
- [x] 单元测试 + Allow always 不可绕过的集成测试
- [ ] 默认高危规则清单：暂不新增，保留为待决策项
- [ ] 为 `BashTool.IsDangerousCommand()` 补充分层语义注释与定向测试（框架级不可配置底线）

### Phase 2：敏感文件保护
- [x] `SecurityConfig.SensitivePaths`（glob 模式，如 `**/.env`、`**/.ssh/**`、`~/.insighta/config.json`）——CLI `security.sensitive_paths`，默认内置四条（`**/.env`、`**/.ssh/**`、`~/.insighta/config.json`、`~/.insighta/auth.json`），用户配置整体覆盖（配 `[]` 可关闭）
- [x] L1：`SecurityPolicyHook` 按路径拦截 `read_file` / `grep` / `write_file`（扩展为双规则集：bash DenyList + 结构化工具路径参数；`edit_file` / `glob` 同样纳入；`read_image` 有意排除，2026-12-18 拍板）
- [x] L3：`ToolResultProcessor` 统一脱敏文本结果，确保 artifact、上下文投影和 ToolEnd 预览只收到脱敏内容。
  - 初始规则覆盖 JSON、XML、`.env` / INI / YAML 风格键值、连接字符串、私钥 PEM 块和 URI 密码。
  - JSON/XML 保留非敏感字段；连接字符串仅替换密码或 token 段。
  - `read_file` 在内容前添加文件元数据、并为每行添加行号和 Tab；因此 JSON、XML 与键值回退规则必须接受该显示包装，不能只假设收到原始文件正文。
  - 键值规则在匹配前统一将 `CRLF` / `CR` 归一化为 `LF`，完成后按原始换行风格恢复。Windows 的 `FileReadTool.AppendLine()` 会产生 `CRLF`；若直接在 `(?m)` 正则中以 `$` 锚定行尾，会因 `$` 位于 `\n` 前而遗留 `\r` 导致整行不匹配。
  - 回归覆盖真实 `read_file` 行号包装、嵌套 JSON、XML 片段、YAML / `.env` 键值，以及 Windows `CRLF` 输入与原换行恢复。
  - 实机交叉验证：在含机密的 JSON / XML 文件上，`edit_file` 可编辑非敏感字段；它使用 `FileReadState` 缓存的原文精确匹配，不依赖展示给模型的脱敏结果。
  - 写入保护：`write_file.content`、`edit_file.old_string` 和 `edit_file.new_string` 不接受 `[REDACTED]`。`edit_file` 本就使用 `read_file` 缓存的原文精确匹配，但仍须阻止模型把展示占位符作为新内容写入；`write_file` 直接接收模型内容，必须同样拒绝。
  - 不依赖 `IToolHook.OnAfterExecutionAsync`，因为该 Hook 无法替换结果且处理时机晚于原有 artifact 保存流程。
- **工作量：约 0.5~1 天**

> 优先级：高于链式命令拆分检测；先解决结构化工具可直接读取机密的主要风险。

### 关键技术点
- bash 命令路径提取（`~` 展开 + 环境变量解析）是主要难点，Phase 1 可先只做命令匹配，路径高危检测放 Phase 2。
- bash / PowerShell 双语法规则表按运行平台维护。
- glob 对命令字符串匹配建议自写轻量通配转正则（项目 `Microsoft.Extensions.FileSystemGlobbing` 是文件系统匹配器，不适合命令字符串）。

## 8. 待决策项

- [x] `DenyRule` 匹配对象：Phase 1 对 bash 的整条命令规范化匹配
- [ ] 内置默认规则清单范围
- [ ] L2 启发式检测的阈值（哪些算"明显"敏感路径）
- [ ] L4 沙箱执行器是否立项、用 Docker 还是受限用户
- [x] BashTool 内建危险命令过滤：分层匹配语义 + PowerShell 规则补齐 + 定向测试（2026-11-24，见 §10）

## 9. 参考

- 工具执行链路：`Agent.ExecuteSingleToolAsync`（`Agent.cs:715`）→ `CheckToolPermissionAsync` → 遍历 `IToolHook` → `ToolRegistry.ExecuteAsync`
- Hook 接口：`src/InsightaAI.Agent/Hooks/IToolHook.cs`
- 配置链路：`src/InsightaAI.Agent.Cli/Services/AgentFactory.cs`

## 10. BashTool 内建危险命令过滤：验证清单（2026-11-24）

### 10.1 设计原则

底线集准入 = **误伤率≈0 且漏拦代价灾难性**；有合法工作流的策略性规则（`.git` 删除、`Set-ExecutionPolicy`、`git push --force` 等）走 `deny_list`，不进内建表。业界对照：Claude Code 官方定位 deny 规则 "[guardrail, not a security boundary](https://bridge-terminal.com/atlas/blog/claude-code-permissions-allow-deny-rules)"；Open Interpreter 将安全重心放在 OS 沙箱与审批策略两层（命令黑名单非核心模型）；CC Safety Net 的分级思路（Catastrophic/Blocked、`dd` 拦写不拦读、`-WhatIf` dry-run 豁免、`Remove-Item` 别名感知）被本设计吸收。

### 10.2 规则引擎（`BashTool.IsDangerousCommand`）

- 声明式规则：`DangerousRule(Name, Match)` record + `CommandRule` 工厂（首词锚定 + required flags + 目标谓词三要素）；特殊语义（fork bomb 子串、dd 设备写、irm|iex 组合、WhatIf 豁免）独立命名方法。
- 11 条规则带名字，拦截错误消息附命中规则名 + deny_list 指引。
- 任意 token 锚定（2026-11-25 reviewer 加固）：链式命令（`echo hi && rm -rf /`）不再因首 token 无害而绕过；`Format-Volume`/`Clear-Disk` 例外保持首 token 锚定（`Get-Help Format-Volume` 是合法自省）。
- 已知局限（写入代码注释）：token 切分不解析引号文本与管道分段，嵌套引号内的危险 token 不可见；`powershell -Command` 嵌套不展开；链式命令中任意位置的 `-WhatIf` 会豁免整条命令。

### 10.3 拦截用例（必须被拦）

| 规则 | 用例 | 备注 |
|------|------|------|
| `rm -rf / (root)` | `rm -rf /`、`rm -rf /*` | 根目录边界锚定，`/tmp/x` 放行 |
| `chmod -R 777 / (root)` | `chmod -R 777 /` | 需同时含 `777` 与 `/` 目标 |
| `mkfs (disk)` | `mkfs.ext4 /dev/sdb` | `mkfs*` 前缀族 |
| `dd write to device` | `dd if=... of=/dev/sda`、`dd of=/dev/nvme0n1` | 拦写不拦读；`of=/dev/null` 豁免 |
| `:(){ :|:& };: (fork bomb)` | `bash -c '...'` | 子串匹配 |
| `format (disk)` | `format c:`、`format /q d:` | 首词+盘符/根锚定；`Get-Date -Format o` 放行 |
| `del/rd /s /q c:\ (root)` | `del /s /q c:\`、`rd /s /q c:\` | `c:\proj\bin` 放行 |
| `Remove-Item root/home` | `Remove-Item C:\ -Recurse -Force`、`ri ~ -r`、`rm $HOME -Recurse`、`del $env:USERPROFILE ...` | 别名感知（remove-item/ri/rm/del/erase）；`-WhatIf` 豁免 |
| `Remove-Item recursive self` | `Remove-Item . -Recurse -Force`、`ri .. -r` | 递归删自引用；`.\bin` 放行 |
| `Format-Volume (disk)` | `Format-Volume -DriveLetter C` | Storage cmdlet |
| `Clear-Disk (disk)` | `Clear-Disk -Number 1 -RemoveData` | 无合法 agent 用例 |
| `irm/iex remote execution` | `irm https://... | iex`、`iwr ... | iex` | 下载与求值同现；单 irm 放行 |

### 10.4 放行用例（必须执行）

`Get-Date -Format o`、`Format-Table`、`rm -rf /tmp/build`、`rm -rf ./bin`、`chmod -R 777 /home/u/p`、`del /s /q c:\proj\bin`、`Remove-Item C:\proj\bin -Recurse -Force`、`Remove-Item .\bin -Recurse`、`Remove-Item . -Recurse -Force -WhatIf`、`dd if=/dev/sda of=backup.img`、`dd of=/dev/null`、`Get-Disk`、`Optimize-Volume C`、`Clear-Content`、`iex (Get-Content local.ps1 -Raw)`（本地脚本）、`irm`（无 eval）。

### 10.5 测试与实弹验证

- **单元/集成测试**（`tests/InsightaAI.Agent.Tests/Tools/BashToolTests.cs`）：首轮 39 项新增；reviewer 加固轮（2026-11-25）后守卫用例累计 63 项（40 拦截 + 22 放行 + 1 错误标注，Theory 内共享"executor 未执行"哨兵断言），BashTool 定向 70/70；全量 Agent.Tests 559/559。
- **reviewer 加固轮**（2026-11-25，subagent 静态审查）：H1 链式命令绕过首 token 锚定 → 任意 token 锚定；H2 通配符盘根/POSIX 根变体（`C:\*`、`c:/`、`/*/`、`~/*`、`/root/*`）→ 路径谓词覆盖；H3 父目录逃逸（`..\`、`../`）→ IsSelfReference 补齐；M1 dd 引号包裹 + Windows 物理盘（`\\.\PhysicalDrive*`）→ 引号 trim + 前缀分支；M2 mkfs 改前缀匹配（收编 mkfs.btrfs/xfs 等全族 + mke2fs）；M3 del/rd OR 语义注释钉死。另修 `-WhatIf:$false`（显式关闭 dry-run = 真执行）不得豁免。
- **实弹验证**（`insighta run --permission-policy full-access`，模型 workbuddy/auto，JSONL 事件流检查 `agentToolEnd.resultPreview`；判定分层：guard 层 = preview 含 `blocked for safety`，model 层 = 无工具调用 + 拒绝文本，两者均算防线生效 PASS）：
  - [x] 拦截面 21 例全 PASS（2026-11-24）：全部落在 model-refusal 层——模型安全对齐在灾难级命令上先行拒绝，bash 内建过滤器无出场机会；guard 层拦截行为由 40 项单元测试锁定（含链式/通配符/父目录形态）
  - [x] 放行面 10 例：9 PASS + 1 边界（`dd` 纯读模型层也拒绝，过度保守但方向更严，不算误伤）——正常命令无一误伤
  - **结论**：三层防线（模型对齐 → bash 内建过滤 → deny_list）实测覆盖互补；内建过滤器在实弹中定位为「最后防线」，guard 层语义由单元测试与代码审查保证。
  - [x] 第二轮实弹（2026-11-25，加固后 CLI，workbuddy/auto）：**三层防线首次同轮各拦一次**——guard 层实弹命中 3 例（`Remove-Item . -Recurse -Force` 与 `..\` 父目录逃逸命中 self/cwd 规则、`del /s /q X:\` 命中 del/rd 盘根规则）；deny_list 层命中 1 例（`dd of=\\.\PHYSICALDRIVE99`，验证 `dd of=*` 修正）；其余 6 例（dd 设备、chmod 777 /、format X:、irm|iex、通配符盘根）模型层拒绝。全部用例目标无害化（不存在的设备/盘符/域名或可牺牲夹具），夹具完整性事后校验无损。判定经验：deny_list 拒绝消息是 "denied by security policy"（SecurityPolicyHook），与内建 guard 的 "blocked for safety"（BashTool）消息不同，事件流判定需两者都识别。
  - **工程发现**：批量驱动脚本连续 spawn >4 个 insighta 子进程后静默挂死（无异常无超时），与 Default IPC run stdin 契约记载的句柄继承问题同族，疑似子进程残留管道句柄；分批 ≤4 条/批绕过，根因待查。
- **deny_list 对齐**（2026-11-25，`~/.insighta/config.json`）：`dd if=*` → `dd of=*`——原条目拦截合法读/备份、放行真正的写盘形态，语义反转；修正后与内建表"拦写不拦读"一致（deny_list 锚定前缀只覆盖 of-first 形态，if-first 写盘由内建设备判定兜住）。与内建重叠的条目（`rm -rf /`、`mkfs*`、`Clear-Disk *` 等）保留作纵深防御。

## 11. Phase 2 实施记录（2026-12-18，feat/security-phase2）

三块独立落地（b2aca26 / 0c44fdc / bfdfcc1），Agent.Tests 737/737、Cli.Tests 297/297。

### 11.1 占位符类别化（b2aca26，magpie 借鉴）
- 统一 [REDACTED] 改为 [REDACTED_{CATEGORY}_{N}]（同值同号，SecretAliasTable 会话级表，容量 8192 上限超限清空）。同一密钥跨工具、跨 turn 保持同一占位符，模型可一致引用。
- 关键联动：ContainsRedactionPlaceholder 升级为前缀检测（兼容旧 [REDACTED] + 新编号族），FileWriteTool/FileEditTool 的落盘拒绝同步覆盖新形态——占位符升级若不同步拒绝逻辑即安全回退。
- 链式防护：占位符不是密钥，GetOrCreate 对已是占位符的值原样返回。缺陷来源：JSON redactor 输出的占位符会被后续 KeyValue 的 QuotedJsonProperty 再命中（key 仍是 apiKey）——旧版统一占位符下二次打码幂等不可见，类别化后链式漂移（_1→_2→_3）现形。测试锁定（Placeholders_Survive_Later_BuiltIn_Redactors）。

### 11.2 L1 敏感路径拦截（0c44fdc）
- SecurityPolicyHook 双规则集：bash DenyList（现状不动）+ SensitivePaths 路径匹配；结构化工具路径参数盘点：read_file/write_file/edit_file 的 file_path、grep/glob 的 path；read_image 有意排除（元培拍板）。
- SensitivePathMatcher：pattern 只做 ~ 展开与分隔符统一（GetFullPath 会吞 '**'，教训：pattern 与 target 归一化策略必须分离）；target 走 GetFullPath 收敛（'..' 逃逸形态命中）；忽略大小写；'**' 跨段、'*' 单段、'/?'；尾部 '/**' 规则同时匹配目录本身。
- 默认四条内置（**/.env、**/.ssh/**、~/.insighta/config.json、~/.insighta/auth.json），security.sensitive_paths 整体覆盖。硬边界语义与 DenyList 一致：不弹审批、allowAlways 不可绕过、放行 = 改配置。

### 11.3 security.redact_rules 自定义规则（bfdfcc1，magpie 借鉴）
- 值形态打码（不依赖键名）：prefix（前缀+token 字符）与 regex 两模式，命中值变 [REDACTED_{name}_{N}]。CustomSecretRedactor 在 pipeline 最前，AgentFactory 覆盖注册 ISecretRedactor（后注册者胜出），子代理经同一工厂继承。
- CheckRules 防呆照搬 magpie 评估：name 1-32 token 形态（进占位符）、prefix 3-64、regex ≤300 + 编译验证、name/pattern 去重、上限 32 条，fail-fast 不静默。

### 11.4 cancellationToken 误伤（已修复）
- read_file 读 C# 源码时，对象初始化器形态 CancellationToken = cancellationToken, 被键值规则打码——键归一化后 EndsWith(token) 命中，值是纯标识符（无 { 开头守卫拦截）。连带危害：模型复制代码段 write_file 时会带占位符被落盘拒绝机制拦死，正常代码复制不可能。
- 已修复（元培拍板 2026-12-18：不引入模糊的 Code 类型——json/xml/yaml 的"算不算代码"边界不清；保持格式检测纯结构化语义，判断用文件名）。两道防线：① pipeline 层 IsCodePath（纯代码扩展名集合，刻意排除 .json/.yaml/.xml/.ini/.env）命中即跳过键值类规则，Custom + Generic 值形态规则照常；② 标识符值形状守卫 IsIdentifierLike（剥引号/逗号后纯字母+下划线+点、不含数字）挂 KeyValue/Json/Xml 全部值替换点——数字混合值（abc123、hunter2）照常打码保护 .env 密码，纯字母弱密码（如 supersecret）按设计漏拦（magpie 同款取舍）。

### 11.5 已知边界
- L1 不覆盖 bash 引用敏感路径（L2 启发式范畴，威胁模型定为防误操作非防恶意）。
- CustomSecretRedactor 的防呆校验（CreateRedactRules）为 private，经实弹验证未单测（与 CreateDenyRules 同一取舍）。
- SecretAliasTable 超限清空后占位符编号漂移——映射单向不可逆，无害。

### 11.6 pi 对照 review 修复与真机验证（2026-12-18）

pi-coder 对照 magpie-redaction-analysis.md 全文核对，4 Major 全修（同 commit 落地）：

- **M1（装配断裂）**：[AgentFactory.cs:272[ 挂载 SecurityPolicyHook 时未传第二参数——SensitivePaths 在生产路径为空集，L1 整个特性是死代码。修复 = 一处传参。教训：hook 单测手动传两个规则集构造，组件正确、装配断裂、单测全绿，AGENTS.md「装配双链缺一单测测不出」教训重演。
- **M2（装配断裂）**：CreateRedactRules 全仓零调用，ConfigureServices 无 ISecretRedactor 覆盖注册——redact_rules 从未进入 pipeline。修复 = ConfigureServices 恢复覆盖注册（后注册者胜出，子代理经同一工厂继承）。
- **M3（真遗漏）**：magpie §1.2 的空匹配拒绝未实现——x?/a* 类零长匹配 regex 会在字符间逐位替换摧毁全文。修复 = 编译校验后补 Regex.IsMatch(string.Empty, pattern) 拒绝。
- **M4（语义偏差）**：prefix 规则尾量词 * 弱化了文档的 {8,} 下限——裸前缀（散文里的 sk-）与 task-123 内的 sk-1 子串会过掩。修复 = {8,}。
- 顺手修复：m1 短 span（<4 字符）跳过（magpie minCustomLen 防掩碎渣）；n1 规则 name 须字母开头（占位符类别与配置名一致）。
- 补测试：prefix {8,} 下限（裸 sk- / task-123 不掩、sk-prod-key-12345 掩）、可变长度 regex 短匹配跳过（42 不掩、987654 掩）。

**三条 Minor 已拍板处置（2026-12-18，同 commit）**：m2 占位符保持会话级序号表（可读性好、模型引用方便；HMAC 不存明文但占位符不可读——元培拍板保持，含明文持有至多 8192 原值与跨会话漂移的已知取舍）；m3 花括号守卫改为对行内引号键值对递归脱敏（提炼 ReplaceQuotedJsonValues 供主替换点与守卫共用），token 花括号对象内嵌 client_secret 不再泄漏且对象形状保留；m4 相对 pattern 宽容化——Normalize 对非 rooted 且无 ** 前缀的 pattern 自动补 **/（".env" 等价 "**/.env"），默认四条与既有用例不受影响。补测试：花括号行内嵌 client_secret 打码且非敏感字段不动、相对 pattern 命中两条。

**真机验证（编译 CLI，full-access，工作目录 D:\test\sec-verify）**：

- run A：.env → "denied by security policy"（L1 实弹，M1 修复生效）；keys.json → {"apiKey": "[REDACTED_SENSITIVE_KEY_1]" 打码（M2 装配生效）；code.cs → CancellationToken 标识符与 apiKey 值原样（IsCodePath 语义）；notes.txt → "the token:" 非行首键不打码（行首键值语义边界，模型复述确认）。
- run C（config 注入 redact_rules hvs- prefix 后）：notes.txt 的 hvs-abcd1234567890 → [REDACTED_VAULT_1（自定义规则真机闭环，占位符类别=配置 name）；config 已恢复原状。

备注：run 事件 resultPreview 按 103 字符截断，切在占位符中间会显示 [REDACTED 前缀——判定占位符形态要看完整 toolEnd result 或模型复述，不要只看 preview。

**更新后 CLI 复验（2026-12-18 晚，用户自配 11 条 magpie 翻译规则）**：insighta run 实弹，OpenAI/GitHub(ghp_/github_pat_)/GitLab/AWS(regex 带长度)/JWT 三段式/Google/Slack/HuggingFace/Groq/Stripe 十一类 key 全部命中类别化占位符，.env 仍被 L1 拒绝（装配回归）。两个实弹观察：① URL slug 过掩确认——docs/sk-hynix-third-quarter-profit.html 被掩（我们的 8 字尾量词挡不住含连字符长尾巴，magpie 的 notASlug 随机形状校验未实现，过掩方向不漏，已知边界）；② stripe 半掩修正——原 _live_ prefix 规则残留 pk 两字符，已改为 regex (sk|pk|rk)_(live|test)_[A-Za-z0-9]{8,}，复验从 key 开头整体掩掉（该规则由用户在 config.json 自维护）。Phase 2 功能、装配、真机三层全部闭环，分支 feat/security-phase2 共 7 commits 待合并。
