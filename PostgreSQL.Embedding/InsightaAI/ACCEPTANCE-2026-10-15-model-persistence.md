# 验收报告：模型与档位持久化链路（CLI 侧）

> 日期：2026-10-15
> 验收范围：`sessions update --thinking` 落盘行为、`run --session` 回落链路、`run --model` 参数语义、能力目录与投影
> 测试产物：`%TEMP%\t1-seed.jsonl`、`%TEMP%\t1-resume.jsonl`、`%TEMP%\t1-resume2.jsonl`、`%TEMP%\mimo-off-test2.jsonl`
> 测试会话：`698cd02ef6a3`（`~/.insighta/sessions/698cd02ef6a3/`，可整目录删除）
> 修复后验证：按 §3 复现命令重跑，预期结果见各条目

## 1. 通过项

| # | 验证点 | 证据 |
|---|---|---|
| A1 | `sessions update --thinking <X>` 落盘到 `~/.insighta/sessions/sessions.jsonl` 该会话记录的 `model_overrides.primary.thinking` | update 后读文件，`"thinking":"Balance"` → `"Off"` |
| A2 | `run --session <id>` 不带参数时**读取并应用** `model_overrides`（回落链路存在） | resume 报错 `Model 'zhipu/glm-5.3-flash' does not declare support for reasoning preference 'off'`（应用动作的直接证据，t1-resume.jsonl sequence 4 `run.failed`） |
| A3 | `--thinking default` = 清除 `thinking` 字段（模型保留），即"恢复模型默认"语义 | update 后 `model_overrides.primary` 仅剩 `model` 字段；resume 恢复正常（exit 0、run.completed） |
| A4 | `run --model` 接受 `provider/modelId` 格式；非法 key 报错 exit 1 | `mimo/mimo-v2.6-pro` 通过；`mimo/nonexistent` 报 `Unknown model`（评审 M1 闭环） |
| A5 | mimo-v2.6-pro 推理关闭端到端生效 | 能力目录条目 + provider adapter 切 `openai` 后，`run --model mimo/mimo-v2.6-pro --thinking off` → `thinkingDelta: 0`（对照 glm-5.3-flash 同场景 4412 条）；`run.completed` 正常收尾 |

## 2. 问题清单（按严重度排序，明日修复对象）

### P1（严重）`run --model` 不回写会话元数据

- **现象**：`run --model mimo/mimo-v2.6-pro --task ...` 创建会话后，`sessions.jsonl` 顶层 `model` 记录为 `glm-5.3-flash`（全局主模型），`provider` 为 `zhipu`。
- **证据**：`sessions list --json` 中会话 `698cd02ef6a3` 的 `model` 投影为 glm，实际该会话由 mimo 创建并执行。
- **影响**：会话级模型选择在创建时就断链——后续 resume 与桌面回放看到的模型都是错的。桌面侧"per-handle selection + 每次 spawn 显式带参"被迫成为唯一可靠路径，会话持久化只能靠补写 `sessions update`。
- **修复方向**：会话创建/续跑时，把当次生效的模型（解析链最终值，含 `--model` 覆盖）写回 `sessions.jsonl` 顶层 `model`/`provider`；或至少在 `model_overrides.primary.model` 中如实记录。

### P2（严重）`sessions update` 槽位污染：只传 `--thinking` 也会改写其他槽位

- **现象**：仅执行 `sessions update --sessionId <id> --thinking balance`，结果 `model_overrides` 三个槽全部被写：
  - `primary.model` 被从顶层 `model` 拷贝为 `zhipu/glm-5.3-flash`（update 前不存在 overrides）
  - `secondary.model` / `vision.model` 被写入 `mimo/mimo-v2.6-pro`（来源是 seed run 的 `--model`，调用方从未指定这两个槽位）
- **推测**：update 实现是"计算当前有效模型选择（run 参数 + 全局默认合并视图）整体快照写入"，而非按传入参数增量更新。
- **影响**：调用方无法只改一个槽位不产生意外副作用；`--thinking` 单独调用会隐式固化 primary.model，且 secondary/vision 的来源不可解释。
- **修复方向**：update 改为增量语义——只写调用方显式传入的槽位/字段；确需快照语义时拆出独立子命令或参数（如 `--sync-effective`）。

### P3（中）写入侧零校验：不支持的档位可成功写入，潜伏到下次 run 才炸

- **现象**：mimo-v2.6-pro 仅支持 `default`/`off`，`sessions update --thinking balance` 照样 exit 0 写入 `"Balance"`；下次 `run --session` 读取侧才报错。
- **影响**：坏数据可静默落盘；消费者（桌面）在写入时得不到任何失败信号，故障延迟爆发且难归因。
- **修复方向**（二选一，需拍板）：
  1. CLI 写入侧校验：update 时解析会话当前模型（overrides → 全局默认），查能力目录（`ModelReasoningResolver` 同一逻辑），不支持即 exit 1；
  2. 维持现状，由调用方（桌面）写入前自校验——需在文档中明确写入侧不保证校验。

### P4（中低）序列化格式不统一

- **现象**（`sessions.jsonl` 同一条记录内）：
  - `thinking` 值为 `"Balance"` / `"Off"`——疑似 C# 枚举 `ToString()` 直出，未走 camelCase/小写序列化，与全文件其他字段风格不一致；
  - 顶层 `model` 为 `"glm-5.3-flash"`（无前缀），`model_overrides.primary.model` 为 `"zhipu/glm-5.3-flash"`（带 `provider/` 前缀），两套标识并存。
- **影响**：读取侧被迫做大小写与格式双重容错；desktop 作为新消费者极易踩坑。
- **修复方向**：统一为小写档位值（`balance`/`off`，与 `--thinking` 参数值一致）；model 标识统一带前缀（或统一不带，选一种）。存量数据需兼容读取。

### P5（中）`config model list --json` 的 `hasReasoning` 投影不读能力目录

- **现象**：
  - `zhipu/glm-5.3-flash`：实际有思考输出（无法关闭），投影 `hasReasoning: false`；
  - `mimo/mimo-v2.6-pro`：能力目录已加条目（strategy none），投影仍 `false`。
- **根因**：投影逻辑自造布尔，未消费 `ModelReasoningCapability.Supported`（已解析数据）。
- **影响**：desktop ThinkingSlider 若按布尔决定档位集，两态投影表达不了"只有开关"的模型（true → 用户能选 balance → CLI 报错；false → off 开关丢失）。
- **修复方向**：投影改为直接输出 `thinkingLevels`（= `Supported` 档位列表，排序 default/fast/off/balance/deep）；`hasReasoning` 可保留为兼容字段（= thinkingLevels.Count > 1）。与桌面设计文档 §B-6/M6 修订联动。

### P6（低）`sessions list --json` 无 thinking 投影

- **现象**：会话行投影只有 `model`/`provider`，无 `thinkingLevel`。
- **影响**：桌面 resume 后无法恢复档位显示（设计评审 B1 的组成缺口之一）。
- **修复方向**：投影补 `thinkingLevel`（取 `model_overrides.primary.thinking`，清除态输出 `null`/`default`）。

## 2.5 修复验证记录（2026-10-16）

修复提交：`1aecffd`、`1941f63`（分支 `research/deepseek-harness-ui`）。验证产物：会话 `f97aba0b43d1`（update 链路）、`86723992a9f4`（run --model 快照）、`c93ed2ce86a9`（run 无 --model）。

| # | 判定 | 证据 |
|---|---|---|
| P1 | ✅ | `run --model zhipu/glm-5.3-flash` → 记录 `model_overrides.primary.model` 快照（86723992a9f4）；无 `--model` → `"model_overrides":null`（c93ed2ce86a9，`RunApplication.cs:135-137` 只在显式传参时建 set）；resume 与记录不一致时回写（`RunApplication.cs:149-155`） |
| P2 | ✅（按 §6.5 修订语义） | 仅 `--thinking balance` → `secondary:{}` / `vision:{}` 保持空跟随全局（旧污染源已修）；无 overrides 的会话首次 update 以顶层 `model`/`provider` 建 primary 基准（`SessionsCommand.cs:402`，来源可解释，非槽位污染）。§3 中"primary.model 不动"的旧预期按 §6.5 修订为准 |
| P3 | ✅ | GLM-5.3-flash（目录无 off 档）`sessions update --thinking off` → exit 1，提示查 `config model list`；单测 `SupportsThinking_Glm53_RejectsOff`。写入侧校验走 `ModelReasoningResolver` 同一判定来源 |
| P4 | ✅ | 落盘值小写 `"thinking":"balance"`（`CamelCaseReasoningPreferenceConverter`）。顶层 `model` 无前缀与 `overrides.primary.model` 带前缀的双轨保留（§7 过渡形态，读取侧已兼容） |
| P5 | ✅ | `config model list --json`：`zhipu/glm-5.3(-flash)` → `thinkingLevels=[default,fast,balance,deep]`；`mimo/mimo-v2.6-pro` → `[default,off]`（`ConfigApplication.ResolveThinkingLevels`，provider 未配置 → `["default"]`） |
| P6 | ✅ | `sessions list --json` 条目含 `thinkingLevel`（f97aba0b43d1 → `"balance"`）；无 override 的会话省略该字段（`WhenWritingNull`） |

### issue #2（GLM-5.3 系默认无思考 → 智谱 400 code 1210）修复

- **根因**：能力目录无 GLM 条目 → resolver 未知模型禁 thinking → Anthropic 协议未定义 `reasoning_effort`，disabled 请求落到智谱 anthropic 兼容端点 → GLM-5.x 思考恒开，`thinking.type=disabled` 直接 400。
- **修复**：
  - 目录新增 `anthropic/glm-5.3`、`anthropic/glm-5.3-flash`：effort 策略，supported=`[default,fast,balance,deep]`（无 off），映射 fast→`low` / balance→`high` / deep→`max`（智谱原生档位）；
  - `ReasoningEffortLevel` 枚举新增 `Max`；
  - `AnthropicRequest` 新增顶层 `reasoning_effort` 扩展字段（Anthropic 原生无此字段；`budget_tokens` 在该端点被忽略，实测 `enabled + reasoning_effort` → 200）；
  - `AnthropicAdapter` Effort 分支由 throw 改为序列化 `thinking.enabled + reasoning_effort + temperature=1`。
- **实机**：`run --thinking fast`（glm-5.3-flash）→ completed（5.5s、短思考，符合 low 档特征）；`deep→max` 档未实测（成本考虑，max 档 ~200s/17K tokens；effort 通路已由 low 实证，deep 仅 effort 值不同）。
- **单测**：`InsightaAI.Agent.Cli.Tests` 136/136、`InsightaAI.Agent.Tests` 390/390 全过。

## 3. 复现命令（修复验证用）

```powershell
# 准备：Debug 产物（能力目录改动需重新构建）
dotnet build src/InsightaAI.Agent.Cli -c Debug
$exe = "src\InsightaAI.Agent.Cli\bin\Debug\net9.0\InsightaAI.Agent.Cli.exe"

# P1：run --model 后查顶层 model 是否回写
cmd /c "`"$exe`" run --model mimo/mimo-v2.6-pro --task `"Reply OK`" "
# → sessions.jsonl 找该会话：顶层 model 应为 mimo-v2.6-pro / provider mimo

# P2：update 只传 thinking，检查 secondary/vision 是否被动
cmd /c "`"$exe`" sessions update --sessionId <id> --thinking off"
# → model_overrides 应只有 primary.thinking 变化，secondary/vision/primary.model 不动

# P3：update 不支持档位应报错
cmd /c "`"$exe`" sessions update --sessionId <id> --thinking balance"
# → 应 exit 1（mimo 仅支持 default/off）

# P4：sessions.jsonl 中 thinking 值应为小写 "off"
# P5：config model list --json 中 mimo-v2.6-pro 应输出 thinkingLevels: ["default","off"]
# P6：sessions list --json 会话行应含 thinkingLevel 字段
```

## 4. 附：本次已完成的配置改动（未提交）

- `src/InsightaAI.Agent.Cli/Assets/model-reasoning-capabilities.json`：新增 `(openai, mimo-v2.6-pro)` 条目，`strategy: none`，`off → thinkingDisabled`（适配器侧零改动，`OpenAIAdapter.ApplyReasoningOff` 已支持该协议）。
- `~/.insighta/auth.json`：mimo provider adapter `openai-response` → `openai`（mimo 文档只验证 chat completions 协议；Responses 适配器 Off 分支仅支持 EffortNone，不适用）。
- 已知限制：mimo 开思考时多轮工具调用要求回传 `reasoning_content`（官方文档），当前 OpenAI 适配器不回传——给 mimo 开非 off 档位前需先解决；本机全局 dotnet tool 为旧版，能力目录条目需重新打包安装后对 `insighta` 命令生效。

## 5. 背景关联

以上 P1-P6 对应桌面模型切换设计（`InsightaAI.Agent.Desktop/docs/insighta-model-selection.md`）评审意见的 B1/B2/B3/M1/M2/M3/M6，实测结论已同步设计修订输入。CLI 侧修复与桌面实施存在依赖：P2（增量语义）决定桌面 `sessions update` 调用方式；P5（thinkingLevels 投影）决定 model-catalog.ts 的数据源。
