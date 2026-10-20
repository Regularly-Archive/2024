# config provider add 批量模型载荷设计

- 状态：**草案**（2026-10-20，桌面 Phase 2 模型域前置侦察产出）
- 范围：`InsightaAI.Agent.Cli`（ConfigCommand / ConfigApplication），**仅设置页配置管理域**
- 决策来源：2026-10-20 与元培侦察讨论（api-key-env 快照语义确认可接受；不做 OAuth；交互编排收缩到 CLI 单接口）

## 1. 背景与定位

桌面设置页（ProvidersPanel）Phase 2 要把数据源从 pi 域切到 Insighta CLI。侦察结论（2026-10-20）：

- CLI 已具备 provider / model 各自完整的 CRUD 命令面（`config provider|model list/get/add/set/remove`），落盘 `~/.insighta/auth.json`（凭证）与 `models.json`（模型定义），与会话域消费同一份数据，切换即闭环。
- **缺口只有一个**：pi 域"添加自定义 provider"表单一次提交 provider + baseUrl + apiKey + **模型列表**（`CustomProviderInput.models`，见桌面 `packages/shared/src/settings.ts`）。CLI 命令面 provider 与 model 正交，桌面侧只能编排 N+1 次 spawn（`provider add` + 逐条 `model add`），models.json 反复 Load/Save，且非原子——中途失败留下半成品 provider。

**域边界（勿混淆）**：本设计只覆盖**设置页的配置管理**——provider 凭证与模型定义的创建/修改（auth.json / models.json 数据面）。会话内选模型（ModelSelectionSet、`run --model` 覆盖、thinking 档位）是已定稿的消费域，见 `model-management-design.md`，两者经 models.json 相接但互不延伸。

## 2. 目标 / 非目标

**目标**

- `config provider add` 新增 `--models-json` 载荷：一次调用完成 provider 创建 + 批量模型定义落盘。
- 原子性：整体预校验，任一条目失败则**整体不落盘**（对齐 `ProviderSetAsync` 校验前置先例）。
- 条目 schema 与 `ModelEntry` 可设置子集对齐，桌面侧映射零损。

**非目标**

- 不做 `provider set --models-json`（往已有 provider 批量补模型）：v1 收敛，单模型走既有 `model add`；若桌面实测确有批量补需求再扩。
- 不改交互式 provider manager（`HandleProviderManagerAsync`）。
- 不做 OAuth / 订阅登录 / 交互式凭证录入（元培 2026-10-20 决策：只配 API key）。
- 不改凭证存储语义：`--api-key-env` 维持设置时快照（解析环境变量值明文落 auth.json），"只设定一次，用完就销毁"由调用方保证。

## 3. 接口设计

### 3.1 命令形态

```
insighta config provider add <name>
  --adapter <openai|openai-response|anthropic|gemini>
  [--base-url <url>] [--api-key <key> | --api-key-env <envName>]
  [--models-json <json>]
```

`--models-json` 缺省时行为与现状完全一致（建裸 provider），向后兼容。

### 3.2 载荷 schema（camelCase，对齐 CLI JSON 输出契约惯例）

```json
[
  { "modelId": "glm-5.3", "maxTokens": 16384, "contextWindow": 128000,
    "capabilities": ["multimodal", "reasoning", "tools"], "enabled": true }
]
```

| 字段 | 类型 | 必填 | 校验 |
|---|---|---|---|
| `modelId` | string | ✅ | 非空；与 provider 名拼成 models.json key（`<name>/<modelId>`） |
| `maxTokens` | int? | — | > 0（复用 `ModelAddAsync` 校验） |
| `contextWindow` | int? | — | > 0 |
| `capabilities` | string[]? | — | 值域 `multimodal/reasoning/tools`（`ModelEntry.KnownCapabilities` 白名单） |
| `enabled` | bool | — | 缺省 true |

**不收** pi 语义字段（`name` / `reasoning:boolean` / `imageInput:boolean`）：语义转换是桌面服务层的职责（§5），CLI 接口保持自身模型语义纯净。

### 3.3 校验与原子性

顺序执行，任一步失败立即返回错误码、**零落盘**：

1. `--models-json` JSON 解析（坏 JSON / 非数组 / 条目非对象 → 参数错误）
2. provider 名不存在（现有语义）；adapter 白名单（现有）
3. apiKey 解析（`TryResolveApiKey` 现有逻辑）
4. 逐条目：modelId 非空、数值 > 0、capabilities 白名单、**key 冲突**（`<name>/<modelId>` 已存在于 models.json → 报 `ConfigModelKeyExists`，对齐 `ModelAddAsync` 行为；不 upsert）
5. 全部通过 → 单次 `auth.Save()` + `config.Save()`（`CliConfig` 本就双文件一起 SaveTo，天然一次落盘）

数组内重复 modelId 视为冲突（第 4 步拼 key 后同查）。

### 3.4 输出

- 成功：沿用现有 `ConfigSaved` + Auth 路径提示；模型条目数追加一行（如 `3 model(s) registered`），复用 `WriteModelLine` 不逐条刷屏。
- `--json` 下 provider add 不输出 JSON（与现状一致）；桌面侧确认成功靠 exit code + 随后的 `provider list --json` 复查。

## 4. 方案取舍记录（为什么是 --models-json）

- **逐条 spawn（桌面编排）**：参数组织可行（纯映射函数），但 N+1 次进程、非原子、models.json 反复读写——元培点否。
- **重复 flag（`--model id1 --model id2`）**：表达不了每模型多字段，拼 `"id:tokens:ctx"` 字符串是 hack。
- **stdin 载荷**：无长度顾虑，但 provider add 是一次性短命令，stdin 读取引入与 AnsiConsole 交互模式的潜在干扰，且桌面 spawn 数组传参本无 shell 转义问题——收益不足。
- **`--models-json`（选定）**：一次调用、单次落盘、schema 显式；Windows 命令行 32k 上限对模型列表 JSON（典型 < 2KB）余量充足。

## 5. 桌面侧映射（消费方契约，desktop 仓库实施时对照）

桌面服务层负责 `CustomProviderModelInput` → CLI 载荷条目的语义转换：

| pi 域字段 | CLI 载荷字段 | 规则 |
|---|---|---|
| `id` | `modelId`（key 由 provider 名拼接） | 直传 |
| `contextWindow` | `contextWindow` | 直传 |
| `maxTokens` | `maxTokens` | 直传 |
| `reasoning: true` | `capabilities` += `"reasoning"` | 布尔 → 能力集成员 |
| `imageInput: true` | `capabilities` += `"multimodal"` | 布尔 → 能力集成员 |
| `name` | —（丢弃） | CLI 无模型显示名字段 |
| 表单 api 下拉 | `--adapter` | 词表映射：`openai-completions→openai`、`openai-responses→openai-response`、`anthropic-messages→anthropic`、`google-generative-ai→gemini`；其余（Vertex/Bedrock/Mistral…）Insighta 无对等，表单应过滤 |

## 6. 测试要点

- 兼容回归：不带 `--models-json` 的 add 行为不变。
- 原子性：载荷第 2 条 capabilities 非法 → 整体失败，auth.json/models.json 均无变更。
- key 冲突：载荷与既有 models.json 撞 key → 报错不落盘；载荷内部重复 modelId → 报错。
- 正路径：N 条目全落盘，enabled/capabilities 缺省值正确（enabled=true、capabilities=null）。
- `provider set --enabled` 批量开关对新增模型照常生效（前缀匹配不受影响）。

## 7. 后续（出本设计范围，备忘）

- 桌面 Phase 2 主笔任务（Codex）：`insighta` 侧 config 服务层 + ProvidersPanel 数据源/CRUD 切换 + api 下拉词表替换 + LoginDialog 在 Insighta 路径隐藏。
- 侦察确认的其余差距（内置模型目录投影、provider set 批量模型）维持不做，待桌面实测再议。
