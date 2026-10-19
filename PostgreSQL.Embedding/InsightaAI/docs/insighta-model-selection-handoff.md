# 模型选择与思考档位：实施交接说明

> 交接日期：2026-10-16。交接人：Insighta（设计/验证）。接手人：实施 Agent（Codex）。
> 前置阅读：`docs/insighta-model-selection-review.md`（评审意见 + CLI 契约补测，本文多处引用其编号 B1/M1/M8 等）。

## 1. 背景与目标

Insighta 桌面工作台（Percho fork）需要统一"会话模型 + 思考档位"的选择语义。CLI 契约已就绪（`run --model/--thinking`、`sessions update`、`sessions list --json` 投影），设计经 subagent 评审（3B/9M/6m/3n）并由元培拍板修复方案。本交接覆盖两块工作：

- **Phase A（CLI 修复，主仓库 InsightaAI）**：一个正确性 bug + 一个投影增强。
- **Phase B（桌面实施，Desktop 仓库）**：按方案 1 重构选择链路。

## 2. 已拍板的设计决策（元培 2026-10-16，勿再议）

| # | 决策 |
| --- | --- |
| D1 | **方案 1：会话 override 是唯一数据源**。桌面 bridge 不维护内存 selection；切换 = `sessions update`；`run` 不带 `--model/--thinking`（回落会话 override） |
| D2 | **切换模型时 thinkingLevel 重置为 default**：一条 `sessions update --model X --thinking default` 同时写两个槽 |
| D3 | **唯一例外：draft 首条消息**。会话尚无 sessionId、无法 update，spawn 必须带 `--model/--thinking`；持久化由 Phase A 的 CLI 对称落盘收口，bridge **不写补写逻辑** |
| D4 | **UI 档位选项按模型能力动态给**（见 Phase A-2 的 supportedLevels 投影） |
| D5 | pi 模型数据源下线，桌面全面切 Insighta；档位收敛为 5 档（default/fast/off/balance/deep），旧 pi 档位（max/medium 等）迁移收敛到 default |
| D6 | `--thinking` 与 `--profile` 互斥（CLI 现状），profile 场景档位通道暂缓，本期不做 |

## 3. 已实弹验证的事实（2026-10-16，勿重复验证）

判定方法：会话 JSONL 中 `thinkingDelta` 事件数（wire 层证据）。样本模型 mimo-v2.6-pro。

1. `sessions update --sessionId X --thinking off` → 落盘 `sessions.jsonl` 该会话记录的 `model_overrides.primary.thinking`。
2. resume（`run --session X`）**不带** `--thinking` 时回落会话 override：有 override → 0 条 thinkingDelta；无 override → 2 条（模型默认）。回落链自洽。
3. `run --model` 只接受 `provider/model` 完整 key；裸 modelId 报错 `Model 'x' (source: run --model) is not configured in models.json`，exit 1。
4. `sessions update` 对非法模型 key、非法档位（如 `medium`）均拒绝，exit 1，报错清晰。
5. `sessions list --json`：有 override 时投影 `model`（完整 key）与 `thinkingLevel`；无 override 时字段省略。
6. **待修 bug**：`run --thinking off` 创建会话时持久态**无 thinking 字段**（`run --model` 会落盘，两者不对称）。跨进程 resume 后 off 静默丢失。
7. `--thinking` 与 `--profile` 互斥：`insighta run --help` 明确 "Ignored with --profile"。
8. 模型能力目录 `src/InsightaAI.Agent.Cli/Assets/model-reasoning-capabilities.json` 已含 mimo-v2.6-pro（`openai` / off→thinkingDisabled，wire 层 `thinking.type="disabled"` 实弹生效）；glm-5.3-flash 不支持关推理（无条目，仅 default 可用）。
9. 部署覆盖 `models.json` 条目的 `reasoning: null`（或缺失）= 回退打包目录，**不等于**未知模型。

## 4. Phase A：CLI 修复（主仓库 `D:\Projects\2024\PostgreSQL.Embedding\InsightaAI`）

### A-1 `run --thinking` 对称落盘（P1 / 评审 §3 新发现节）

- 位置：`src/InsightaAI.Agent.Cli/Apps/Run/RunApplication.cs`。先读 `--model` 现有落盘路径（新会话创建 + resume 两个分支），`--thinking` 照同一路径写入 `model_overrides.primary.thinking`。
- 语义：`--thinking default` 在持久层写 `default` 还是清除字段，以 `sessions update --thinking default` 的既有行为为准，两者必须一致（评审 M2）。
- 落盘时机与 `--model` 完全对齐：`run --session` resume 时若同时带了 `--thinking`，同样更新 override。
- 测试：ModelManagementTests 补断言——run 创建后 sessions.jsonl 含 thinking；与 sessions update 写入格式逐字段一致。

### A-2 `config model list --json` 增加 `supportedLevels` 投影

- 数据源：能力目录该 (adapter, model_id) 条目的 `supported` 集合；无条目模型 → `["default"]`。
- 现有 `hasReasoning` 布尔保留不动（兼容），但 UI 改用 supportedLevels（布尔表达不了 mimo 的 `{default, off}` 两档）。
- 测试：有/无目录条目、部署覆盖存在时以覆盖为准（`ModelEntry.Reasoning ?? catalog` 语义，见 `ModelReasoningResolver.cs:23`）。

### Phase A 验收

- [ ] `run --model X --thinking off` 创建会话 → sessions.jsonl 落盘 `{model, thinking}`；次日裸 resume 行为保持 off（thinkingDelta=0）。
- [ ] `config model list --json` 输出 `supportedLevels`：mimo-v2.6-pro 为 `["default","off"]`，未知模型为 `["default"]`。
- [ ] 既有测试全绿；新增测试覆盖上述两点。

## 5. Phase B：桌面实施（Desktop 仓库 `D:\Projects\2024\PostgreSQL.Embedding\InsightaAI.Agent.Desktop`）

### B-1 档位常量拆分（评审 M8/M9，shared 包）

- `packages/shared/src/thinking.ts`：`THINKING_LEVELS`（5 档）+ 保留 `PI_THINKING_LEVELS`（7 档，仅供 model-prefs 脏值过滤，命名/注释标明 pi 语义）。
- **必须定义顺序语义**：产品档位枚举序 ≠ 强度序。强度轴建议 `off < fast < balance < deep`，`default` 独立于强度轴（= 跟随模型默认）。`clampThinkingLevel` 的"就近收敛"只在强度轴上进行；`ThinkingSlider` 渲染顺序按此定义，`default` 的展示位置显式决定（建议单独成档或排首位），不得依赖数组下标隐含强度。
- 引用面：全仓 grep `THINKING_LEVELS|isThinkingLevel|ThinkingLevel` 列清单再动手（评审 M9），覆盖 IPC 校验、会话元数据、测试 fake、ui-state 迁移。

### B-2 bridge：删除内存 selection，切换走 sessions update（D1/D2/D3）

- `packages/backend/src/insighta/bridge.ts`：移除 `RunEntry.selection` 及 per-handle selection；`setModel` → `update(sessionId, {model: X, thinking: "default"})`；`setThinkingLevel` → `update(sessionId, {thinking: X})`。
- update 经 session-ops 封装；**按 kernelId 去抖**（只发尾值，评审 m3）。
- **失败闭环**：update 失败（CLI exit 1）→ renderer 乐观回滚 + 用户提示（评审 B3 的剩余一半；补写逻辑不存在了，这是唯一失败面）。
- 拦截作用域：`setModel/setThinkingLevel` 拦截必须按 `isInsighta(sessionId)`/`enabled()` 分流，pi 会话不得静默吞掉（评审 M4）。
- draft 首条消息（D3）：spawn 带 `--model/--thinking`；Phase A 完成后持久化由 CLI 收口，bridge 无补写。
- 清理：`InsightaBridgeOptions.thinking`、`closeSession/deleteSession` 的 selection 相关代码一并移除（评审 m4/m5——单源后天然消失）。

### B-3 重启恢复

- `openSession`/首条 prompt 前：`sessions list --json` 读 `model` + `thinkingLevel` 作为 UI 初始状态（字段缺失 = default）。评审 B1 就此关闭。

### B-4 renderer

- 模型选择器数据源：`config model list --json`（enabled 过滤、主模型置顶），档位选项按 `supportedLevels` 动态给（D4）。
- 切模型后档位 UI 重置为 default（D2）。
- 旧 ui-state / 快照中的脏档位（`medium` 等）迁移到 default（评审 M3：backend 侧白名单校验，不得只靠 renderer clamp）。
- i18n：5 档文案（en/zh）；pi 回落路径的档位 label lookup miss 按"不保真"接受，但 `enabled()` 必须是环境变量开关而非运行时降级（评审 n1）。

### Phase B 验收（评审 n2 基础上收敛）

- [ ] 切模型 → sessions.jsonl 出现 `{model: X, thinking: "default"}`；后续消息 wire 层模型正确。
- [ ] 切档位 → 后续 spawn 无 `--thinking`，行为符合 override（mimo off → thinkingDelta=0）。
- [ ] 模拟 update 失败 → UI 回滚且提示，无中间态残留。
- [ ] 重启桌面 → UI 显示模型/档位与 CLI 实际生效行为一致。
- [ ] 脏值 `medium` 全链路（ui-state → backend → CLI）任一层被拦，不产生 exit 1 的首条消息失败。
- [ ] `INSIGHTA_BACKEND=0`：三个新拦截不炸，pi 会话功能不回归。
- [ ] 非推理模型（supportedLevels=["default"]）档位锁定，发消息不传非法档。

## 6. 环境与约定（踩过的坑，照做省时间）

- PowerShell：无 `&&`（用 `;`）；`run` 的 task 是位置参数，含空格文本一律走 `--task-file`（已存在引号解析坑）。
- 测试隔离：操作 `~/.insighta/{config,models,auth}.json` 前备份、完毕恢复；`~/.insighta/sessions/sessions.jsonl` 是所有会话的共享索引，测试会话用完删除对应目录与索引行（或用专用 project_id 便于清理）。`USERPROFILE` 环境变量伪造 HOME 无效。
- 验证 wire 层行为看会话 `messages.jsonl` / run stdout JSONL 的 `thinkingDelta` 计数，别用 token 估算。
- CLI 可执行文件：全局 `insighta`（改主仓库代码后需重新 build/install 全局工具再验证）。
- **不执行 git commit**——改动完成后报告，由元培决定提交。
- 评审全文与补测数据：`docs/insighta-model-selection-review.md`；思考控制协议细节：`docs/architecture/llm-reasoning-control-handoff.md`（§8 为最新增补）。
