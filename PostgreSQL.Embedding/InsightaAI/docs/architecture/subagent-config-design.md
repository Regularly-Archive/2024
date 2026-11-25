# Subagent 配置统一设计（`subagent` 节点）

状态：草案 v1（2026-11-20，元培提出）
关联文档：`subagent-approval-policy-design.md`、`agent-invocation-design.md`、`docs/TODO.md` #34/#41

## 1. 动机

当前与 subagent 相关的配置散落在三处，形态不一：

| 配置 | 现状位置 | 形态 |
|---|---|---|
| 审批策略 | `CliConfig.SubagentApproval`（`subagent_approval` 顶层节点） | config 可配 |
| 单次委托路数上限 | `DelegateTool.MaxDelegations = 10` 硬编码 | 不可配 |
| 并发上限 | `DelegateTool.DefaultMaxConcurrency = 4` 常量，`CliAgentRuntime` 用默认值注册 | 不可配 |
| 子代理默认工具轮次 | `definition.MaxToolRounds ?? 15`（Adapter 与 RunApplication 两处硬编码 fallback） | 仅定义级可配 |

问题：审批策略是唯一入 config 的 subagent 治理项；并发与路数是实弹调过的安全参数（4 并发曾触发上游限流），只能改代码；后续 S2 的 per-agent deny patterns、可能新增的超时等参数没有归置。统一到 `subagent` 节点后，CLI 命令面（config get/set）可以顺理成章接入。

## 2. 目标配置结构

```jsonc
// config.json
{
  "subagent": {
    "approval": "silent",        // silent | passthrough
    "max_delegations": 10,       // 单次 delegate 调用最大路数（1-10）
    "max_concurrency": 4         // 并发闸门（1-10，强制 ≤ max_delegations）
    "default_max_tool_rounds": 15  // 子代理 MaxToolRounds 未声明时的 fallback
  }
}
```

### 兼容性

- **不做旧键兼容**（元培拍板 2026-11-20）：顶层 `subagent_approval` 键删除，统一为 `subagent.approval`，旧 config 文件按最新结构手工迁移（或删掉该键走默认值 silent）。
- core（`InsightaAI.Agent` / `InsightaAI.Agents.Subagents`）不感知 CliConfig——数值经构造参数 / `AgentCreationOptions` 传入，与现有 `DelegateTool(handler, maxConcurrency)` 通道一致。

## 3. 各字段决策

### 3.1 approval（迁移自 subagent_approval）

语义不变（D2 拍板：Silent 基线，config 只能收紧不放宽——注意 passthrough 相对 silent 是"放宽交互"但非"放宽授权"，维持原结论）。消费点不变：`CliInsightaSubagentAdapter` 仍从 `template.Config` 读，仅属性路径改为 `Config.Subagent.Approval`。

### 3.2 max_delegations（默认 10）

- `DelegateTool.Definition` 的 schema `maxItems` 与执行期校验都取此值。schema 是注册期生成的字符串，需改为插值。
- 约束：`1 ≤ max_delegations ≤ 10`。上限 10 是防请求体失控的护栏，不允许放开。
- 注意：单次调用路数超过并发闸门时，超出部分排队等待，这是既有语义（`SemaphoreSlim` 闸门），无需联动校验。

### 3.3 max_concurrency（默认 4）

- 注入 `DelegateTool` 构造参数（现有通道，`CliAgentRuntime.cs:164` 从默认值改为读配置）。
- 约束：`1 ≤ max_concurrency ≤ max_delegations`（并发超过单次路数上限没有意义）。
- pi 外部子代理是 Node 进程，4 是实弹验证过的保守值；文档注明调高风险（限流/进程数）。

### 3.4 default_max_tool_rounds（默认 15）

- 替换 `CliInsightaSubagentAdapter.cs:316` 与 `RunApplication.cs:590` 两处 `?? 15` 硬编码。
- per-definition `MaxToolRounds` 仍是第一优先级；此值只是 fallback。
- ad-hoc 克隆的 15 同源收敛（`CliSubagentDelegationHandler.BuildAdHocDefinition`）。
- 主代理的 `max_tool_rounds` 顶层配置不动，两者语义不同（主代理循环 vs 子代理循环）。

### 3.5 不收进来的项（明确排除）

- per-definition 字段（model / toolNames / capabilities / instructions）：属子代理定义，非全局治理，留在 `~/.insighta/subagents/{id}/subagent.json`。
- PermissionPolicy：run 任务级显式决策，不入 config（既有拍板）。
- pi adapter 的 5s grace timeout 等进程细节：无需求，暂不暴露。
- S2 的 per-agent deny patterns：属定义级字段，落地时进 subagent.json，不进全局节点。

## 4. CLI 命令面

`config get/set` 白名单追加（沿用现有标量键机制）：

- `subagent.approval`（silent / passthrough）
- `subagent.max_delegations`（1-10 整数）
- `subagent.max_concurrency`（1-10 整数，≤ max_delegations）
- `subagent.default_max_tool_rounds`（正整数）

`config get` 默认展示整节；`--json` 输出 camelCase `subagent` 对象（沿用 ConfigApplicationTests 锁定的投影惯例）。范围外值报错 stderr + exit 1。

## 5. 实施拆解

1. `CliConfig`：新增 `SubagentConfig` 嵌套类 + `Subagent` 属性，删除顶层 `SubagentApproval` 及其 `subagent_approval` 键。
2. `DelegateTool`：`MaxDelegations` 从常量改为构造参数（schema 插值 + 执行校验），保留 10 为默认。
3. `CliAgentRuntime`：注册 DelegateTool 时传入并发值；`MaxDelegations` 随 handler/template 链传递（具体走 `CliHostTemplate` 或 adapter 构造参数，实施时按最小改动定）。
4. Adapter / RunApplication / DelegationHandler：`?? 15` → 读配置 fallback。
5. `ConfigApplication`：白名单 + 校验 + 投影。
6. 测试：config round-trip、DelegateTool schema/校验、范围拒绝。

## 6. 开放问题（实施前与元培确认）

1. `max_concurrency ≤ max_delegations` 是否强制校验（建议：是，写入时校验）。
2. CLI 命令面是否本次一并做，还是先落配置结构、命令面后续补（建议：一并做，改动小）。
