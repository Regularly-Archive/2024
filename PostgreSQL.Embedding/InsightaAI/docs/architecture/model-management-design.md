# 模型管理增强设计 v3：ModelSelectionSet、run 单次覆盖、会话级模型记录

- 状态：**已定稿**（2026-10-14 Review 通过：run 覆盖语义确认为临时子任务通道、快照规则明确主必填/辅选填、旧记录 key 映射用 provider+model 拼接、补 provider 批量停用用例）
- 日期：2026-10-14（v1 2026-10-13；v2 整合 ChatGPT 讨论与会话继承裁决；v3 收敛全局/会话为同一结构 `ModelSelectionSet`）
- 范围：`InsightaAI.Agent.Cli`（CliConfig / ConfigApplication / RunApplication / AgentFactory / ChatApplication）、`ModelEntry`、`SessionRecord`、桌面对接契约（P2.5）
- 决策来源：2026-10-13~14 与元培多轮讨论；ChatGPT 设计交流（[分享链接](https://chatgpt.com/share/6aced462-f930-83ea-8c0b-6ddfefac98bf)）中经甄别吸收的部分

## 1. 背景

Desktop 模型配置存在断层：设置页与 ModelPicker 的目录来自 pi SDK（`~/.pi/agent/models.json`），而 `insighta run` 会话的模型来自 `~/.insighta/models.json` 的 `primary_model`——桌面选择对 insighta 会话零影响（`agent-host.ts` 参数面无 `--model`）。CLI 侧同时缺少模型开关（模型无法停用）、能力声明（无法表达图像/推理/工具支持）与会话粒度模型指定。

## 2. 目标 / 非目标

**目标**

- `ModelEntry` 增加 `enabled`（模型开关）与 `capabilities`（能力集）。
- provider 级启用/停用 = 批量命令（`config provider set --enabled`），派生态显示，不持久化。
- 全局配置与会话记录收敛为同一结构 `ModelSelectionSet`（`model_defaults` / `model_overrides`），解析链统一。
- `run --model/--secondary-model/--vision-model` 单次覆盖，服务宿主为次要任务显式指定模型的场景。
- 会话级模型记录：会话内切换只影响当前会话；全局配置是新会话的初始参数。
- 统一解析链与 fallback：`run 覆盖 > 会话记录 > 全局 > 主模型兜底`。
- 模型禁用 = 选择模型时就看不到 + 运行时拒绝（单一语义）。

**非目标**

- 不做 provider 级持久化状态；不做停用前模型状态快照恢复（enable 是命令不是 undo）。
- 不做图片输入功能本身（`capabilities.multimodal` 先落数据模型）。
- 不改 PiBackend（`~/.pi/agent/models.json` 维持 pi SDK 私有）。
- 不做模型自动降级 / 静默替换。
- v1 不为辅助槽位（secondary/vision）暴露 thinking 配置面（§6.4）。

## 3. 数据模型

### 3.1 ModelEntry（models.json）：模型定义

```json
{
  "zai/glm-5.3": {
    "model_id": "glm-5.3",
    "context_window": 128000,
    "max_tokens": 16384,
    "enabled": true,
    "capabilities": ["multimodal", "reasoning", "tools"],
    "reasoning": { "strategy": "effort", "default": "default", "mapping": {} }
  }
}
```

| 字段 | 类型 | 缺省 | 语义 |
|---|---|---|---|
| `enabled` | bool | `true` | 模型开关。false = 选择器不显示 + 运行时拒绝。旧文件无此字段 = true（零迁移） |
| `capabilities` | string[]? | null | 能力集显式声明。已知值 `multimodal` / `reasoning` / `tools`（`ModelEntry.KnownCapabilities`）。**未声明（null/空）= 未知，不做能力校验** |

- `enabled` 是 per-model **唯一真相**；序列化 `JsonIgnore(WhenWritingDefault)`（true 不落盘）。
- `reasoning` 映射维持现状。`capabilities.reasoning` 是"能否推理"，`Reasoning` 是"如何控制强度"，分工不重叠。
- `DeclaresMultimodal(ModelEntry)` 三态辅助：true / false / null（未声明）。

### 3.2 ModelSelectionSet：模型槽位选择集（全局与会话共用）

```csharp
// 一个槽位的选择（主/副/视觉复用同一结构）
public class ModelSelection
{
    [JsonPropertyName("model")]    public string? Model { get; set; }               // provider/model key；null = 未选择（跟随/兜底）
    [JsonPropertyName("thinking")] public ReasoningPreference? Thinking { get; set; } // null = 模型默认（default 档）
}

// 三槽位选择集
public class ModelSelectionSet
{
    [JsonPropertyName("primary")]   public ModelSelection Primary { get; set; }
    [JsonPropertyName("secondary")] public ModelSelection Secondary { get; set; }
    [JsonPropertyName("vision")]    public ModelSelection Vision { get; set; }
}
```

同一类型在两处实例化，语义对称：

| 位置 | 字段名 | 语义 |
|---|---|---|
| `config.json`（CliConfig） | `model_defaults` | **全局默认选择集**——新会话的初始参数 |
| `SessionRecord` | `model_overrides` | **会话选择集**——相对全局的会话级值（primary 也不例外），槽位无值 = 跟随全局 |

命名说明：槽位叫 `ModelSelection`（"一个槽位的选择"）而非 `ModelOverride`——放 defaults 里叫"覆盖"语义不贴。

```jsonc
// config.json
"model_defaults": {
  "primary":   { "model": "zai/glm-5.3",       "thinking": null },
  "secondary": { "model": "zai/glm-5.3-flash",  "thinking": null },
  "vision":    { "model": "zai/glm-5.3-flash",  "thinking": null }
}
```

- `model_defaults.primary.thinking` 是**新会话 thinking 快照的正规来源**（copy-on-create 三字段一起快照，§6.3）。
- v1 命令面不暴露 thinking 写入（`config set` 不加 thinking 键）；桌面需要时直接写此字段——结构开放、配置面克制。

### 3.3 Provider 启用/停用：批量命令，不持久化

Provider 不新增持久化字段。启用态从模型集合派生（`config provider list --json` 输出 `state: enabled|disabled|partial`，查询时计算）：

```
config provider set <name> --enabled false  ≡  for each model in provider: enabled = false（一次写盘）
config provider set <name> --enabled true   ≡  for each model in provider: enabled = true
```

**明确接受的边缘行为**（命令语义自洽）：

1. `--enabled true` 不恢复停用前的逐模型状态（一律全开）——enable 是命令不是 undo。
2. provider 全停后新增模型默认 `enabled = true`（派生态变 partial）——不猜意图，UI 明示新模型状态。

### 3.4 enabled = 选择器可见性 = 运行时可用性

历史设计中 desktop 的 `hiddenModels`（UI 可见性）与运行时可用性是两个概念，导致"隐藏的模型仍可被恢复为当前选中 / API 直接调用"。本设计合并为单一语义：

- **选择模型时就看不到**：所有模型选择器只列 `enabled` 的模型。
- **运行时拒绝**：`enabled=false` 的模型即使被指名也启动报错。
- desktop 的 `hiddenModels` 迁移为对 `model.enabled` 的读写（P2.5），不再维护平行字段。

### 3.5 capabilities 消费

| 场景 | 行为 |
|---|---|
| 视觉模型 fallback 到主模型 | **必查 `DeclaresMultimodal`**：显式非多模态 → 拒绝 fallback，`read_image` 报"主模型不支持图像，请配置视觉模型"；支持或未声明 → 允许 |
| `vision_model` 指向显式声明非 multimodal 的模型 | Warning 日志（不阻断）；未声明不提示 |
| 主模型非 multimodal + 用户传图 | 降级 read_image——本次只落数据模型，链路等图片输入功能 |

## 4. CLI 命令面

### 4.1 `config model add/set`

- `add <key>`：`--enabled <true|false>`（缺省 true）、`--capabilities "multimodal,reasoning,tools"`（值域校验，未知值报错）
- `set <key>`：`--enabled <true|false>`（缺省 null = 不修改）、`--capabilities`（覆盖）、`--clear-capabilities`
- `config model remove` 三引用守护不变

### 4.2 `config provider set <name> --enabled true|false`

批量写该 provider 下所有模型的 `enabled`，一次写盘；与其他 `provider set` 选项可组合，只作用于模型集合。

### 4.3 投影契约（JSON）

```jsonc
// config model list/get --json 条目
{ "key": "zai/glm-5.3", "provider": "zai", "enabled": true, "capabilities": [...], "modelId": "glm-5.3" }
// config provider list/get --json 条目增加
{ "state": "enabled|disabled|partial" }
// config get --json 输出 modelDefaults 新结构（ModelSelectionSet）
```

apiKey 明文输出决策不变。

### 4.4 config set 键名与存储结构的映射

`config set primary_model / secondary_model / vision_model` 短键名**保留**（人类输入习惯），内部映射写入 `model_defaults.<slot>.model`；JSON 投影输出 `modelDefaults` 新结构（桌面消费投影不受影响）。指向 `enabled=false` 的模型：**警告不拒绝**（批量操作顺序不被卡住），运行时硬报错兜底。

### 4.5 兼容迁移

旧 config.json 的 `primary_model` / `secondary_model` / `vision_model` 键：读取时迁移进 `model_defaults`（仿 `MigrateModelsIfNeeded` 一次性迁移，保存后清理旧键）；`CliConfig.PrimaryModel` 等保留为计算属性委托到 `ModelDefaults`，现有调用点零改动。

## 5. 运行时

### 5.1 EnsureModelUsable（统一校验入口，已实现）

`CliConfig.EnsureModelUsable(auth, modelRef, source)`：未配置 → 报错；`enabled=false` → 报错；provider 不在 auth.json → 报错。失败抛 `InvalidOperationException`，**绝不静默换模型**。校验点：解析链产出的有效模型、`chat` 启动、run 覆盖传入时。

### 5.2 run 参数 = 单次覆盖（不持久化）

```
insighta run --session <id> --model <key> --secondary-model <key> --vision-model <key> [--thinking <档位>]
```

- **语义**：只对本次 run 生效，**不修改会话记录**。典型场景：宿主为**临时子任务**（非 profile）显式指定便宜模型，避免占用最好的主模型。这是"系统默认模型 + 按需临时替换"的语义（与会话切换分离）。后期与 profile 对齐——profile 最终解析为相同的三槽位参数，`--profile` 互斥为过渡语义。
- 三参数与 `--profile` 互斥（profile 锁自己的模型）；`--thinking` 维持既有 profile 忽略语义。
- 会话内切换模型是**独立操作**（§7），与 run 覆盖分离——"传了次参数"不等于"改了会话模型"。

### 5.3 模型解析链（统一槽位遍历）

**优先级：`run 覆盖 > 会话记录（model_overrides）> 全局（model_defaults）> 主模型兜底`**

解析对三槽位统一执行（伪代码）：

```
foreach slot in [primary, secondary, vision]:
    model   = runOverride[slot].model   ?? session.model_overrides[slot].model   ?? config.model_defaults[slot].model
    thinking= runOverride[slot].thinking?? session.model_overrides[slot].thinking?? config.model_defaults[slot].thinking
if slot == secondary and model == null: model = primary（无条件兜底）
if slot == vision    and model == null: model = primary（必查 DeclaresMultimodal，§3.5）
每个产出的 model 统一过 EnsureModelUsable
```

| 槽位 | 兜底 |
|---|---|
| primary | 无（必须有值，缺失即启动报错） |
| secondary | **主模型**（无条件） |
| vision | **主模型**（必查 `DeclaresMultimodal`） |
| thinking（各槽位） | 模型默认（default 档 = 不干预） |

## 6. 会话级模型记录（SessionRecord.model_overrides）

### 6.1 数据结构

`model_overrides` 是 `ModelSelectionSet`（§3.2），三槽位复用同一结构：

```jsonc
// SessionRecord 新增（StorageModels.cs）
"model_overrides": {
  "primary":   { "model": "zai/glm-5.3",       "thinking": "balance" },
  "secondary": { "model": "zai/glm-5.3-flash",  "thinking": null },
  "vision":    { "model": null,                 "thinking": null }
}
```

- 槽位 `model: null` = 该槽位跟随全局；`thinking: null` = 模型默认。
- 主模型槽位的 `thinking` 承载 Desktop 的推理强度切换。

### 6.2 继承语义

| 规则 | 行为 |
|---|---|
| **创建会话（copy-on-create）** | 全局是新会话的**初始参数**：把 `model_defaults` 整体快照进 `model_overrides`（主模型必填、始终快照；辅助槽位 secondary/vision 选填，全局未配置的槽位不落快照、保持 null = 跟随全局） |
| **会话内切换** | 只更新该会话的 `model_overrides`（独立通道 §7），其他会话与全局零影响 |
| **全局配置变化** | 不修改任何已有会话的 `model_overrides`；只影响此后创建的新会话，以及 `model_overrides` 缺字段的旧会话（fallback 链自然覆盖） |
| **解析** | §5.3 统一槽位遍历 |

> 对比 ChatGPT 方案的取舍：其主张"主模型快照、辅助模型动态跟随全局"（混合继承），本设计统一为 **copy-on-create 快照**——一条规则覆盖三个槽位，会话创建后配置稳定，代价是全局调整不自动传导到存量会话（可接受：辅助模型极少改，且 fallback 链对缺值旧会话仍生效）。此为明确取舍，不作为 bug 修复。

### 6.3 thinking（推理强度）

- **主模型槽位**：`thinking` 有效。Desktop 聊天框右侧可切换（会话级）；CLI `run --thinking` 单次覆盖。产品档位维持 `default/fast/off/balance/deep`（与 desktop 7 档的映射在 P2.5 定）。
- 初始值：创建会话时从 `model_defaults.primary.thinking` 快照；桌面可在创建前以 `ModelPrefs.thinkingLevel`（per-model 档位偏好）决定写入值。全局缺省 null = 模型默认。
- 切换模型时：保留该槽位的 `thinking` 设置；新模型不支持该档位时由现有推理控制层报错（未知模型仅支持 default，非 default 显式请求报错），不静默降级。

### 6.4 辅助槽位 thinking：结构存在，v1 恒 null

`secondary.thinking` / `vision.thinking` 字段**不暴露任何配置入口**（CLI 参数与桌面 UI 均不开）——摘要/压缩的思考强度是成本决策（`SummaryService` 固定 `off`，2026-09 辅助任务成本控制），不是用户偏好；read_image 一次性描述任务同样无需控强度。未来有需求再开配置面，结构不挡路。

### 6.5 旧记录兼容

`model_overrides` 缺失的旧会话记录：primary 从旧 `SessionRecord.Model` 字段读取（该字段保留，创建时仍记录），secondary/vision 落全局 → 主模型兜底。不迁移历史数据，读取时映射。

**2026-12-25 口径统一（元培拍板）**：`sessions.model` 存裸 modelId、provider 分列（run 原有格式为基准，chat 创建点已对齐）；`model_overrides` 各槽位仍存完整 `provider/model` key（两条通道本就一致）。读取宽容消化存量：`CliConfig.ToModelReference` 判 model 列含 `/` 则原样用（统一前 chat 会话），否则按 provider/model 拼接（统一后新格式）——此前无条件拼接会产出 `zhipu/zhipu/...` 双前缀，chat 会话经 run resume 必挂。`--profile` 锁模型校验用 `StripProviderPrefix` 剥前缀比较，同样兼容两代格式。

宽容消费点全集（pi review 枚举锁定）：run `ResolveModelSelections` 旧记录映射、run `--session` resume 的 `effectivePrimary`、`sessions update` 的 §6.5 固化基准、chat `/model` 的 overrides 固化基准、`--profile` 锁校验。**启发式前提不变量：ModelKey 本身不含 `/`**（当前 models.json 约定）——含 `/` 的裸 id（如 openrouter 的 `anthropic/claude` 形态）会被 `Contains('/')` 误判为 legacy 完整引用；若未来引入此类 modelId，需改用显式格式标记（版本列）替代启发式。

## 7. 会话切换通道

切换会话模型 = 更新 `SessionRecord.model_overrides` 的独立操作（`sessions update --model/--secondary-model/--vision-model/--thinking`，或宿主经等价接口写入）：

- 切换前校验目标模型 `EnsureModelUsable`（禁用/未配置立即拒绝）。
- 清除槽位覆盖（恢复跟随全局）与覆盖分开操作（`--clear-*-model`）。
- Desktop 的 ModelPicker 切换走此通道；`run` 参数不承担切换。

## 8. 桌面对接（P2.5，本仓库只定契约）

1. `agent-host.ts` 参数面补 `--model/--secondary-model/--vision-model`（断层闭合）；普通发消息只传 `--session`（模型由解析链决定）。
2. ModelPicker 数据源迁 `config model list --json`（过滤 `enabled`）；`hiddenModels` 收编为 `model.enabled`。
3. 行末三态 Switch 绑 `config provider set --enabled`（派生态渲染）；逐模型 Switch 绑 `config model set --enabled`。
4. 会话切换走 §7 通道；thinking 切换写 `model_overrides.primary.thinking`。
5. 设置页 provider 表单迁移命令面的缺口：连通性测试（CLI 无 `config provider test`）——补命令或保留桌面自实现，P2.5 定。
6. thinking 档位映射：desktop 7 档 ↔ 5 档产品档位，转换层 P2.5 定。

## 9. 验收标准

> 1-15 吸收自 ChatGPT 讨论（字段名已换实际字段），16-19 为本设计补充。

| # | 场景 | 预期 |
|---|---|---|
| 1 | 全局主模型 A，创建会话 | `model_overrides.primary.model = A`（快照） |
| 2 | 会话 A 用 A，全局主模型改为 B | 会话 A 仍用 A |
| 3 | 全局主模型为 B 时创建会话 B | 会话 B 记录 B |
| 4 | 会话 A 切换为 C | 只有会话 A 变化，全局与其他会话不变 |
| 5 | 切换会话 A 主模型 | 全局默认不变 |
| 6 | 禁用会话 A 使用中的模型 | 下一次 run 启动报错（`EnsureModelUsable`），不静默替换 |
| 7 | 模型不可用时用户手动切换 | 更新会话记录后正常执行 |
| 8 | 重新启用原模型且会话尚未切换 | 会话恢复可用（记录从未被改） |
| 9 | 修改全局副模型 | 未覆盖副模型的会话（槽位 null）跟随新配置 |
| 10 | 会话覆盖副模型 | 全局副模型变化不影响该覆盖 |
| 11 | 清除会话副模型覆盖 | 重新跟随全局副模型 |
| 12 | 禁用视觉模型 | 不影响普通对话（视觉未触发） |
| 13 | 应用重启 / 会话 resume | 会话模型选择与 thinking 保持不变 |
| 14 | 多会话并发执行 | 不发生跨会话模型串用 |
| 15 | 旧会话记录缺 `model_overrides` | primary 从旧 `Model` 字段映射，辅助落全局，正常运行 |
| 16 | `run --model X` 单次覆盖 | 本次用 X，**会话记录不变**，后续 run 回到会话模型 |
| 17 | 副模型无配置、主模型可用 | 副模型 fallback 主模型 |
| 18 | 视觉模型无配置、主模型显式非 multimodal | 拒绝 fallback，read_image 报"主模型不支持图像" |
| 19 | 旧 config.json 主/副/视觉键 | 迁移进 `model_defaults` 后正常读写，旧键清理 |

## 10. 实施清单与测试计划

**改动清单**（✓ = 已实现）

- `ModelEntry`：`enabled` / `capabilities` / `KnownCapabilities` / `DeclaresMultimodal` ✓
- `CliConfig.EnsureModelUsable` ✓
- `RunRequest` 三参数 + `--profile` 互斥校验 ✓
- `RunApplication` 主/副模型接线 + `ValidateConfig` 替换 ✓
- `AgentCreationOptions.VisionModelOverride` + `AgentFactory` 合并、multimodal 警告 ✓
- `ModelSelection` / `ModelSelectionSet` + `CliConfig.model_defaults`（含 §4.5 迁移、`PrimaryModel` 等计算属性过渡）
- `SessionRecord.model_overrides` + 解析链（§5.3 槽位遍历）+ 旧记录映射（§6.5）
- `sessions update` 切换通道（§7）
- run 参数语义：单次覆盖（不写会话记录）——确认现状实现即此语义
- `config model add/set` 的 `--enabled/--capabilities/--clear-capabilities`
- `config provider set --enabled` 批量命令 + `state` 派生态投影
- `config model/provider list/get` 投影扩展；`config get --json` 输出 `modelDefaults`
- `config set *_model` 短键名映射新结构 + 指向禁用模型的警告
- `ChatApplication` 启动校验替换
- 视觉 fallback 能力检查（§3.5）
- CliStrings 双语资源

**测试计划**

- ConfigApplicationTests：enabled/capabilities 增删改投影、值域拒绝、provider 批量写盘原子性、派生态计算、§4.5 旧键迁移
- ModelEntry 序列化 roundtrip：旧 JSON 缺字段 = 默认值、`enabled=false` 落盘 true 省略
- ModelSelectionSet / SessionRecord：解析链（覆盖 > 记录 > 全局 > 兜底）、槽位 null 语义、旧记录映射、`run` 覆盖不修改记录
- RunProtocolTests：`--model` 单次覆盖生效、disabled 硬报错、`--profile` 互斥
- AgentFactory：视觉 fallback 能力检查与 multimodal 警告分支
- 验收标准 §9 逐条对应用例
