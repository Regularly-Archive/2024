# AgentContextUsageChangedEvent 设计

> 状态：✅ **已定稿**（2026-11-05 元培确认；触发粒度按 round 级别执行——每个 `message_end` 后真实校准）
> 日期：2026-11-03 初稿 / 2026-11-05 v2 修订 / 2026-11-07 v3 改名
> v3 改名要点（元培拍板）：事件更名 **AgentContextUsageChangedEvent**（wire: `agentContextUsageChanged`），desktop 内部事件名同步 `context_usage_changed`——与 `session_info_changed` 命名风格一致；估算帧 50-token 去抖 + 校准帧天然必变，"changed" 语义成立。
> v2 修订要点：
> 1. **混合口径**（拍板）：运行中保留字符估算 + 每次 LLM 响应完成后以真实 `usage.input + output` 校准——估算做过程、真实做终点
> 2. 事件增加 `IsEstimated` 来源标志
> 3. 新增 §3 口径权威性论证（与 compaction 触发同源）
> 4. 新增 §9 LAN/移动端消费设计（v1 缺口）
> 5. 修正 wire 形状笔误（`agentContextUsage` camelCase——v3 已更名 `agentContextUsageChanged`）、补 desktop mapper/类型工作量
> 6. 明确 percent 统一策略与 80% 触发上限的展示语义

## 1. 背景与问题

Desktop 端 `ContextRing` 组件已存在，但数据来源是**轮询式 API**（`getPi().getContextUsage({ sessionId })`），在以下事件后触发刷新：

- `message_end`
- `tool_execution_end`
- `turn_end`
- `agent_settled`
- `compaction_end`
- `session_info_changed`

**问题**：对话进行中（Turn 中间、LLM 流式输出过程中），环形组件显示的是上一轮的旧值，无法反映当前实时上下文占用。

```
Turn 1 结束 → 占用率 50%（环显示 50%）
Turn 2 进行中 → LLM 正在流式输出 → 环仍显示 50%
  → 用户发了一条新消息，上下文增加 → 环不知道
  → 工具调用追加了结果 → 环不知道
Turn 2 结束 → 占用率 68% → 环刷新为 68%
```

**根因**：`getContextUsage()` 是请求-响应式 API，只能在特定事件节点被动查询。上下文占用是**连续变化的**，但没有对应的**流式事件**让 desktop 实时感知。

**约束**：CLI 不持久化每条消息的 token 数（messages.jsonl 无 usage 字段），历史消息没有权威的 token 记录——运行中**只能估算**。真实值只在每次 LLM API 响应的 `usage` 里闪现。

## 2. 目标

新增 `AgentContextUsageChangedEvent`，让 desktop 端**事件驱动**地实时更新环形组件：

1. **运行中**（每轮 LLM 请求前）：推估算值，保证环随对话推进而动；
2. **响应后**（每次 LLM 响应完成）：推真实值（API `usage`），保证环在停顿时显示准确值。

估算做过程、真实做终点；两者通过 `IsEstimated` 标志区分。

## 3. 口径设计：预算基准（内核权威口径）

### 3.1 为什么分母用预算而非整个窗口

环要回答的问题是「**离压缩还有多远**」，而内核的硬约束与 compaction 触发逻辑全部基于预算口径——事件直接复用同一套数，环读数与内核行为严格对齐：

```
AvailableInputTokens = MaxContextTokens − ReservedForOutput        ContextBudget.cs:84
ReservedForOutput    = model.MaxTokens ?? 16_384                   AgentFactory.cs:229（动态跟模型）
三级压缩触发线        = AvailableInputTokens × 45% / 65% / 80%      ContextBudget.cs:69-79
ShouldCompact        = estimatedTokens ≥ 触发线                    MicroCompact/SessionMemory/Traditional 策略
estimatedTokens      = EstimateTokens(_messages)                   ContextManager.cs:46
_messages            = system prompt + 全部消息                     Agent.cs:666（FromSystem 入列）
```

三个加分项：

- 分母与 compaction 触发分母**严格同源**——三套候选口径（预算 / contextWindow / 有效窗口）中唯一与内核实际行为对齐的；
- `ReservedForOutput` 动态取模型的 `MaxTokens`，不写死；
- 分子含 system prompt + text/thinking/toolCall/toolResult 逐 block 估算，口径完整。

### 3.2 已知的系统性偏差（记录在案，非阻塞）

| 偏差 | 量级 | 影响 | 处置 |
|------|------|------|------|
| 字符估算误差（CJK 1.5 / Latin 4 chars/token） | 自标 ±15% | 环读数漂移 ±15pp（128K 预算下 ≈ ±19K tokens） | 可接受；UI 标注「估算值」 |
| 工具 schema 定义未计入分子（`tools` 参数不在 `_messages`） | 2K–10K tokens | 系统性**低估**，compaction 实际触发点晚于设计意图；方向安全（预算余量 20% + Reserved 兜底，不会爆窗口） | §13 后续优化；`ReservedForOutput` 配置过小的模型需注意安全边界变薄 |
| 图片固定 2000 tokens（`ContextManager.cs` ImageBlock 分支） | 实际 1K–十几 K | 多模态落地后会系统性失真 | §13 后续优化（按分辨率估算） |

### 3.3 与 desktop 旧口径的关系

desktop 现有 `getContextUsage()`（pi-backend.ts:811）透传 Pi 的 `tokens / contextWindow`——`context-evaporation/extension.ts:66` 已确认该分母在 1M 窗口模型上语义错误。**统一方向：以本事件的预算口径为准**：

- Insighta 会话：环完全由事件驱动（§8），不再回查 getContextUsage；
- Pi 会话：无本事件，维持现有轮询路径（Pi 的真实 usage 来源不同，不强行统一，标注差异即可）。

## 4. 事件定义

```csharp
namespace InsightaAI.Agent.Models;

public sealed record AgentContextUsageChangedEvent : AgentEvent
{
    public override AgentEventType Type => AgentEventType.ContextUsage;

    /// <summary>当前上下文占用 token 数：
    /// IsEstimated=true 时为消息列表字符估算值；false 时为 LLM API 返回的真实值（usage.input + usage.output）</summary>
    public int ContextTokens { get; init; }

    /// <summary>来源标志：true = 运行中估算；false = 响应后真实校准</summary>
    public bool IsEstimated { get; init; }

    /// <summary>可用输入预算（MaxContextTokens - ReservedForOutput）</summary>
    public int AvailableInputTokens { get; init; }

    /// <summary>最大上下文窗口</summary>
    public int MaxContextTokens { get; init; }

    /// <summary>已用预算百分比（0-100）；预算 ≤ 0 时兜底 0</summary>
    public double UsageRatio => AvailableInputTokens > 0
        ? (double)ContextTokens / AvailableInputTokens * 100
        : 0;
}
```

> v1 的 `EstimatedTokens` 更名为 `ContextTokens` 并加 `IsEstimated`——两个字段混填一个槽位语义含糊；加标志后 UI 可选消费（如估算值半透明显示），调试时一眼分辨来源。

**与已有事件的关系**：

| 事件 | 携带上下文信息 | 触发时机 | 关系 |
|------|-------------|---------|------|
| `AgentContextCompactedEvent` | `PreCompactTokens` / `PostCompactTokens` | Compaction 完成时 | 紧随其后的 ContextUsage 事件（压缩后估算）自动反映低值 |
| `AgentTurnEndEvent` | `AgentResult.EstimatedContextTokens` | Turn 结束时 | turn 级汇总统计，与本事件的 UI 推送职责不同，不冲突 |
| **`AgentContextUsageChangedEvent`（新增）** | `ContextTokens`（双来源）+ 预算三字段 | 请求前（估算）/ 响应后（真实） | 见 §5 |

## 5. 触发位置与策略（双来源）

### 5.1 估算事件：每轮 LLM 请求前

在 `AgentLoop.RunAsync()` 中，**每轮循环顶部**检查一次——在 `CompactIfNeededAsync()` 之后、`AgentRoundStartEvent` 之前：

```csharp
// AgentLoop.cs, CompactIfNeededAsync 之后
var current = context.EstimateTokens();
if (ShouldReportContextUsage(current))
{
    yield return new AgentContextUsageChangedEvent
    {
        SessionId = context.SessionId,
        ContextTokens = current,
        IsEstimated = true,
        AvailableInputTokens = context.AvailableInputTokens,
        MaxContextTokens = context.MaxContextTokens,
    };
}
```

**位置选择的理由**（承 v1）：

- 放在 `CompactIfNeededAsync` 之后：若本轮触发 compaction，估算反映压缩后低值，环看到骤降——正常行为，无需额外处理；
- 每轮只查一次：工具结果追加后，下一轮循环顶部自动覆盖，`EstimateTokens()` 反映追加后的状态。

**阈值去抖（保留 v1 选项 B）**：维护 `_lastContextUsageReported`，差值 < 50 tokens（≈ 一句话长度，128K 预算下 0.04%，环上肉眼不可见）不上报；`AgentTurnStart` 时重置为 0，确保新 turn 首次变化一定触发。

### 5.2 真实事件：每次 LLM 响应完成后

**每次 `message_end`（LLM 响应完成）后**发一次真实校准事件：

```csharp
// AgentLoop.cs, LLM 响应处理完成后（usage 可用处）
yield return new AgentContextUsageChangedEvent
{
    SessionId = context.SessionId,
    ContextTokens = usage.InputTokens + usage.OutputTokens,
    IsEstimated = false,
    AvailableInputTokens = context.AvailableInputTokens,
    MaxContextTokens = context.MaxContextTokens,
};
```

**取值口径**：`usage.input + usage.output`，而非仅 input——

- `usage.input` 是**请求时**的输入；响应完成后消息列表已追加了 output 部分，取两者之和才是「响应完成后的当前占用」；
- 若只取 input，每次校准系统性偏低一个 output 的量（数百至数千 tokens）。

**多轮工具链（turn 内多个 round）**：每次响应后都发真实事件——最后一次的 `usage.input` 已累积此前全部上下文，因此**最后一个真实事件即当前最准占用值**，校准粒度随工具链自然加密。

**事件量评估**：一个 5-round 的 turn ≈ 5 个估算事件 + 5 个真实事件 = 10 个；50 轮 turn 最多 ~100 个，与流式 delta（数千）相比仍是极小量级。真实事件不需要阈值去抖——`message_end` 本身就是低频节点，且真实值的每次变化都值得上报。

### 5.3 compaction 判断与环的口径关系（明确不承诺一致）

- **compaction 判断维持估算口径**：每轮请求前必须做判断，此刻没有真实值可用；且三级阈值体系（45%/65%/80%）按估算标定，保持确定性、可测试；
- **环的终值是真实值**：两者之差 = 估算误差（§3.2），UI 不承诺环读数与压缩行为严格一致；
- 估算系统性偏低（漏 tools schema）时，turn 结束环会规律性**上跳**到真实值——方向可预测，观感优于随机漂移。

## 6. 事件流时序

```
AgentTurnStartEvent
  ↓
  [用户消息追加]
  ↓
CompactIfNeededAsync
  ↓
AgentContextUsageChangedEvent (IsEstimated=true)   ← 🆕 触发点①（压缩后 / LLM 请求前）
  ↓
AgentRoundStartEvent
  ↓
... LLM 流式输出 ...
  ↓
message_end（usage 可用）
  ↓
AgentContextUsageChangedEvent (IsEstimated=false)  ← 🆕 触发点②（响应后真实校准）
  ↓
AgentRoundEndEvent
  ↓
... 工具调用 → 工具结果追加 ...
  ↓
（下一轮循环 → 触发点①估算 → ...）
  ↓
AgentTurnEndEvent（含最终 EstimatedContextTokens，turn 级汇总，与本事件无关）
```

## 7. Run 协议序列化

在 `RunJsonlWriter` 中无需特殊处理——`AgentContextUsageChangedEvent` 继承自 `AgentEvent`，走现有 `RunApplication` 透传逻辑（原样写入 run JSONL）。序列化 discriminator 经 `AgentEvents.cs` 的 `JsonDerivedType` attribute 声明：

```csharp
[JsonDerivedType(typeof(AgentContextUsageChangedEvent), "agentContextUsageChanged")]
```

**wire 形状**（修正 v1 笔误）：wire 协议用 `$type` 判别 + camelCase，与 `agentTurnStart` / `agentContextCompacted` 一致：

```json
{ "$type": "agentContextUsageChanged", "sessionId": "...", "contextTokens": 52000,
  "isEstimated": false, "availableInputTokens": 111416, "maxContextTokens": 127800 }
```

**历史回放兼容**：存量 run JSONL 无此事件，回放后环无值，由 desktop 的 getContextUsage 初始拉取兜底（§8）——无需迁移。

## 8. Desktop 端消费

### 8.1 转换层（v1 缺失，已补）

Insighta wire 事件到 Pi 形状 SessionEvent 的转换在 `packages/backend/src/insighta/event-mapper.ts`——需新增映射 case：

```typescript
// InsightaWireEvent 联合类型加成员；mapEvent 加 case：
case "agentContextUsageChanged": {
    return {
        type: "context_usage_changed",          // Pi SessionEvent 命名风格（snake_case）
        sessionId: event.sessionId,
        tokens: event.contextTokens,
        contextWindow: event.maxContextTokens,
        availableInputTokens: event.availableInputTokens,
        percent: event.usageRatio,
        isEstimated: event.isEstimated,
    };
}
```

`packages/shared/src/session.ts` 的 SessionEvent 联合类型同步加 `context_usage_changed` 成员（payload 复用 `ContextUsageInfo` 字段 + `availableInputTokens` / `isEstimated` 扩展）。

### 8.2 Reducer 直接消费（Insighta 会话主路径）

事件自带全部字段，reducer 直接更新状态，**无需回查 API**：

```typescript
case "context_usage_changed": {
    const info: ContextUsageInfo & { isEstimated?: boolean } = {
        tokens: event.tokens,
        contextWindow: event.contextWindow,
        percent: event.percent,
        isEstimated: event.isEstimated,
    };
    return { ...state, contextUsage: info };
}
```

### 8.3 Hook 与 Pi 会话兼容

- `use-context-usage.ts` 的 `REFRESH_EVENTS` 加 `"context_usage_changed"`：**Pi 会话**（无此事件）维持现有轮询路径，零干扰；Insighta 会话 reducer 主导后，该路径退化为兜底（初始拉取、异常兜底）；
- `ContextRing` 组件无需修改（已消费 `ContextUsageInfo`）；可选增强：`isEstimated=true` 时环半透明渲染；
- 新会话页（sessionId null）行为不变。

### 8.4 展示语义（评审补充）

- **环到不了 100%**：TraditionalCompact 在预算 80% 触发（ContextBudget.cs:79），压缩后骤降回低位——80% 是事实上限，属压缩机制的正常表现，需在方案与用户文档中写明；
- **停顿期即准确期**：真实校准事件落在 message_end 后，用户读回复/打字的停顿窗口内环显示真实值；运行中为估算值。

## 9. LAN / 移动端消费（v1 缺口，本次补设计）

**现状区分**：LAN 的 stats 显示（MetaGroup `↑ input · ↓ output · $cost`）来自 bridge `RunEntry.stats`（`message_end` 的 usage **累计**）——计费口径；占用环是窗口口径（当前填充度）。两者语义不同，**并存不混用**。

**决策：后置为第二步**（desktop ContextRing 落地验证后实施），接口路径如下（SessionEvent 流已通，预计 +0.5 人日）：

1. `packages/backend/src/lan/server.ts` 的 `handleEvent` 加 case：`event.type === "context_usage_changed"` → broadcast SSE 帧 `event: "context_usage_changed"`；
2. `packages/shared/src/lan.ts` 的 `LanSseFrame` 联合类型加成员；
3. lan-web `store-pure.ts` reducer 加 case（stats 区新增占用显示）+ `store.ts` SSE 监听列表加 `"context_usage_changed"`（**教训**：EventSource 对未监听的命名事件静默丢弃——ask/ask_resolved 曾因此漏接，见 insighta-lan-observer.md §Phase 3）；
4. 快照兜底：连接建立/重连时拉一次初始值（`getStats` 扩展字段或独立快照方法，随实施定）。

## 10. 与 getContextUsage API 的关系

`getContextUsage()` **仍然保留**，用于：

- 打开会话时的初始数据拉取（含存量历史会话——JSONL 无本事件）；
- Pi 会话的持续性数据源；
- LAN Observer 等被动观察者的快照兜底（§9）。

`AgentContextUsageChangedEvent` 是增量推送，两者互补，不替代。

## 11. 工作量（v2 修订）

| 项 | 内容 | 估计 |
|----|------|------|
| 内核库 | 事件定义（双来源字段）+ AgentLoop 双触发点 + 阈值去抖 | 0.5 人日 |
| Run 协议 | discriminator 注册 + 序列化测试 | 0.5 人日 |
| Desktop | mapper case + shared SessionEvent 类型 + reducer/hook 消费（v1 漏计 mapper/类型） | 1 人日 |
| 测试 | 内核触发时序 + mapper 映射 + reducer 单元测试 | 0.5 人日 |
| **合计（desktop ContextRing）** | | **2.5 人日** |
| LAN/移动端（后置第二步） | §9 全路径 | +0.5 人日 |

## 12. 风险与边界

- **高频触发**：每轮 1 估算 + 每响应 1 真实，50 轮 turn 最多 ~100 个事件，可控；
- **Compaction 骤降**：压缩后紧随的估算事件反映低值，环「骤降」是正常行为；
- **80% 事实上限**：环正常情况下读不到 80% 以上（TraditionalCompact 先触发），写进用户文档防误解；
- **估算误差**：±15% → 环 ±15pp 漂移（128K）；UI 标注估算值；
- **偏差方向**：漏 tools schema 导致估算系统性偏低，compaction 触发点晚于设计意图但方向安全；`ReservedForOutput` 被配置得很小的模型（`model.MaxTokens` 小）安全边界变薄，需在配置校验时提示；
- **双 backend 一致性**：Pi 无本事件走轮询，停顿期两者都显示真实值（Pi 源自 API usage），仅运行中行为不同（Pi 不更新 vs Insighta 估算推送）；
- **预算 ≤ 0**：`UsageRatio` 兜底 0（配置错误场景，ConfigBudget 校验时提示）；
- **与 Telemetry 的关系**：本事件是 UI 事件，不进 Telemetry pipeline；用量统计仍走 `AgentTurnEndEvent` + Telemetry metrics。

## 13. 后续优化（非阻塞）

1. **锚点 + 增量估算**：记录上一次 `usage.input` 与当时消息条数，下轮估算 = 锚点 + 仅新增部分的估算——全量 ±15% 误差缩为增量部分的小误差。注意 compaction 后消息列表被重写，锚点需重置（回退纯估算）。对 compaction 判断精度有价值，第一版不做。
2. **图片按分辨率估算**：多模态设计（multimodal-support-design.md）落地时同步替换固定 2000 tokens。
3. **tools schema 计入分子**：按会话工具集静态估算补入，或请求组装时实测。
