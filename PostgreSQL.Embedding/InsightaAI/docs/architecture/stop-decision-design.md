# Stop 判定机制设计（Stop Decision）

> 状态：设计定稿（2026-11-26，元培与 Insighta CLI 侧会话讨论收敛），Step 1 实施 handoff。
> 评审：pi-coder 一轮（2026-11-26，APPROVE-WITH-FIXES）——4 MAJOR + 12 MINOR 已全部处置（SessionId 入上下文、Severity 降为遥测归因、注入模式二分 RequestProjection/History、desktop 发布时序条款、过渡态档位、fail-open、行号校正等）；两处被质疑的外部引用经 web 核实均真实（claude-code#55754、promptabcd.com）。
> 范围：AgentLoop 终止判定的可扩展化——StopCheck 功能骨架 + `TodoStopPolicy` 首策略（Soft 档）；无人值守 Hard 档与 inbox 策略为后续 Step，本文只锁定契约与边界。
> 关联：[cross-session-collaboration-survey.md](../references/cross-session-collaboration-survey.md)（唤醒机制六家调研与 §4.8 纵向信箱，本文 inbox 线的前传）；[core-instructions-design.md](../prompts/core-instructions-design.md)。

## 1. 背景

当前 AgentLoop 的终止条件有两个：达到 `MaxToolRounds`（默认 15）、模型未发起 ToolCall。引入 todo 工具（todos.json 状态文件 + Layer 4E 注入）之后，这套判定暴露出新的诉求：**agent 应该能持续工作**——清单里还有 pending 项时，模型经常在长会话中途"认为没有 tool call 就自己结束了"。

社区共识与我们的判断一致：经典 agentic loop 的"模型自声明完成"是最弱的终止信号。Anthropic 在长任务 harness 研究中实证了系统性失败模式——"后续 agent 环顾四周、看到已有进展、就宣称完工"；Claude Code 的 Stop hook 机制（模型想停 → 验证客观判据 → 不过则弹回继续）正是对这个问题的工程化回答。

同时，未来 inbox（消息驱动唤醒）机制要求框架具备"向运行中/收束中的 turn 注入消息"的能力。终止判定与消息注入在机制上同源：都是"turn 收束时刻的干预"。本设计把它们统一在一个扩展点上。

## 2. 问题

### 2.1 "无 tool call" 把三种状态混为一谈

| 模型行为 | 人在环场景（chat / desktop IPC） | 无人值守场景（脚本 run） |
|---|---|---|
| a. 真做完了 | 正确终止 | 正确终止 |
| b. 忘了还有活（todo 有 pending 却停下） | **应弹回** | **应弹回** |
| c. 在等用户输入（提问/求确认） | 正确终止（人马上回答） | 停 = 死锁（没人回答） |

当前三者走同一个出口（Completed）。chat 里 b 是最主要的泄漏源：任务跨多轮、清单滚出注意力窗口后，模型"回答完这轮"就停，pending 留在 todos.json 里无人认领。无人值守场景里 c 则是致命的：模型停下来提问，没有人回答，run 结束，任务停在需要决策的地方。

### 2.2 完成信号不可验证

todo 是模型自己写、自己标的。stop 判定若读 todos.json，天然是**弱判定**：能防"遗忘"（清单滚出视野），防不了"偷懒"（模型为收工清空清单再停）。本设计的定位必须诚实：**买的是"清单永不滚出视野"，不是"模型永不摸鱼"**。强判定（外部验证：测试绿、构建过、goal done criteria）属于 Goal/无人值守线的后续工作。

### 2.3 注入机制缺失

现状"机制性消息"都是 ad-hoc 的伪装用户消息，至少两处：输出收尾管线的截断续写/空文本重试指令（`FinalizeTextResponseAsync` 内 `Message.FromUser` 请求级投影）；未来 inbox 消息、steer 指令也将需要同类能力。缺一个统一的"注入管线"：来源标记、投影规则、渲染规则。**收尾 prompt 不在此列（2026-12-14 定稿）**：`HandleMaxRoundsExceededAsync` 的收尾 prompt 语义是框架的"最终请求"而非机制注入，保持裸 `FromUser` 是正确形态（见 §4.10 Step 1 定稿记录）。

### 2.4 护栏不对称

AgentConfig 只有 turn 级护栏（MaxToolRounds、单次 MaxTokens）。模型想停时系统没有任何干预点；模型跑偏时也没有 stuck 检测（OpenHands 式语义重复检测）。前者是本设计主体，后者为正交护栏（见 §4.9）。

## 3. 现状

### 3.1 终止判定（AgentLoop.cs）

- 主循环 `for (round = 1..MaxToolRounds)`；`toolCalls.Length == 0` 且有可见文本 → `CreateCompletedTurnEndEvent` + `yield break`（`AgentLoop.cs:248-291`）。**该分支没有任何干预点**，是本设计的植入位置。
- 撞上限 → `HandleMaxRoundsExceededAsync`（`AgentLoop.cs:337-436`）：`Tools=[]` + `Temperature=0` 强制生成总结；收尾 prompt 以 `snapshot.Add(Message.FromUser(prompt))` 注入**请求级投影**，不入历史——2026-12-14 定稿：这是"最终请求"的正确形态而非待治理的伪装（语义边界见 §4.10 定稿记录）。
- 空文本止损（收尾管线后仍无正文 → Completed）与 LLM 错误路径与本研究正交，不动。
- `AgentTurnEndEvent` 携带 `Result: AgentResult`，`Status`（Completed/Failed）位于 AgentResult 上，无收束原因字段，宿主无法区分"自然完成"与"撞上限腰斩"。

### 3.2 消息与注入基础

- `Message` 领域模型已带 `Id`（12 位）；`MessageConverters` 双向映射领域消息与 `MessageRecord`（messages.jsonl 持久化）。
- todos.json：`SessionTodoStore` 原子读写；`TodoContextFormatter` 生成 Layer 4E 只读注入视图；`AgentTodosChangedEvent` 在落盘成功后发出。**循环对 todos.json 无感知**——todo 状态变化不影响任何终止判定。
- desktop 每轮 spawn `insighta run`（IPC 模式），stdin 目前只路由 permission.response / ask.response；chat 为交互式进程。两者都在环，无人值守 = 无宿主 stdin 的 run。

### 3.3 可复用资产

- Hook 体系（`IToolHook` / `IAgentEventHook` / `IUserPromptEventHook`）：stop 判定的 hook 化有现成模式可循。
- channel-watch 的 LoopGuard（desktop fork，内核无关）：自写抑制 / hash 去重 / 防抖 / 乒乓熔断——inbox 线防环直接复用。
- run IPC 的 ask 超时降级（UnansweredNote）：Hard 档"模型提问无人答"的既有答案。

## 4. 方案

### 4.1 设计原则（拍板记录）

1. **StopCheck 是功能，Todo 是其中一种策略**（元培拍板）：开关语义绑定功能，不绑定第一个具体策略；未来 inbox 等策略以同一接口插入，配置面零变化。
2. **配置面只有全局一个开关**（元培拍板）：`AgentConfig.EnableStopCheck`，无会话级覆盖。
3. **策略集合与 Soft/Hard 档位归宿主装配**，用户不感知：chat 与 desktop IPC 同属"人在环"（desktop 每轮 spawn run 但 bridge 在环，本质等价 chat），装配 Soft 档；无宿主 stdin 的裸 run 装配 Hard 档。
4. **Goal 不进 turn 级 stop 判定**：goal 未完成 → 继续运转 = AutoGPT 任务队列模式换名（队列由远期意图构成，永远不为空 → 永不终止）。Goal 的正确位置是 Layer 4 方向注入 + 宿主级长周期调度（cron/daemon 检查进展再开新工作），不进本管线。
5. **绝不切断在途工具调用**（六家调研不变量 #2，survey §3）：所有注入发生在 round 边界或 turn 收束点。

### 4.2 分层架构

```
用户配置面（冻结）
  AgentConfig.EnableStopCheck = true/false（默认 false，行为零变化）

宿主装配面（AgentFactory / AgentBuilder）
  策略集合：注册哪些 IStopDecisionPolicy
  StopCheckMode：Soft（有宿主交互通道）/ Hard（无人值守裸 run）

策略面（可插拔，各自读自己的状态源）
  TodoStopPolicy   → 经注入的 todo 存储抽象读 todos.json（Step 1）
  InboxStopPolicy  → 经 inbox 存储抽象读 inbox 目录（Step 3，未来）
```

策略**自己读自己的状态源**（经构造注入的存储抽象，AgentLoop 与管线不碰文件系统）；`StopEvaluationContext` 携带 `SessionId`（策略定位状态源的钥匙——TodoStopPolicy 读 todos.json 必需）、最后一条助手消息、当前轮次、本 turn 已轻推/block 次数、当前档位。

### 4.3 核心契约

```csharp
/// <summary>Stop 判定策略：模型想停（无 tool call 即将收束）时被询问是否放行。</summary>
public interface IStopDecisionPolicy
{
    Task<StopDecision> EvaluateAsync(StopEvaluationContext context, CancellationToken ct);
}

public sealed record StopDecision
{
    /// <summary>true = 放行结束；false = 有未完成工作，请求继续。</summary>
    public bool AllowStop { get; init; }

    /// <summary>拒绝时必填的反馈文本（多策略反馈由管线合并为一条注入消息；
    /// 管线对 null 兜底通用文案，防御空注入）。</summary>
    public string? Feedback { get; init; }

    /// <summary>仅用于遥测归因与措辞归因（见 §4.4 Severity 语义），不决定行为档位。</summary>
    public StopDecisionSeverity Severity { get; init; }
}
```

植入点：`AgentLoop` 的 `toolCalls.Length == 0` 分支（`AgentLoop.cs:248` 起），**位于正常完成出口（构造 Completed 事件）之前**；分支内的空文本止损出口（`AgentLoop.cs:265` 附近）保持现状不询问。被拒 → 注入反馈消息 + `continue`（消耗一个新 round，受 MaxToolRounds 总护栏约束）。管线通过 Agent 注入的委托/接口进入 AgentLoop，AgentLoop 不感知具体策略与存储，保持"不关心基础设施"的分层纪律。

### 4.4 管线语义（裁决合并与节奏控制）

- **档位唯一决定行为**：`StopCheckMode`（宿主装配）是行为档位的唯一事实源——Soft/Hard 的上限、措辞族、放行语义全部由它驱动。`StopDecision.Severity` **不参与行为裁决**，仅用于遥测归因（哪个策略在什么严重度下拒绝）与措辞归因；这是刻意的一源单值，避免"策略说 Hard、装配是 Soft"的双源矛盾。
- **Soft 档**：任一策略拒绝 → 触发一次轻推；**所有拒绝策略的 Feedback 合并为一条注入消息**（"todo 还有 2 项未完成；inbox 有 1 条新消息"一次说完）——绝不逐策略烧轮次。模型再次停 → 放行（`StoppedAfterNudge`）。
- **Hard 档**：任一策略拒绝 → 必须继续；连续 block 达 `MaxStopHookBlocks`（3）→ 放行（`StopCheckGaveUp`）。
- **边界行为**：`round == MaxToolRounds` 时不发起轻推（没有下一轮可继续，`continue` 会隐式落出循环混淆收束原因），直接走正常完成或撞上限路径。推导钉死：若轻推发生在倒数第二轮、模型在最后一轮停止 → 收束原因记 `StoppedAfterNudge`（轻推确实发生过且模型随后选择停），非 `Natural`。
- **策略异常 fail-open**：策略抛异常 → 视为 `AllowStop = true` + Warning 日志（与 Hook 体系 `SafeInvokeHookAsync` 先例一致）——护栏不能反向卡死循环。
- **节奏控制归管线**：轻推上限（Soft=1）、block 上限（Hard=3）是管线字段；策略只表达"判断"，不自带上限逻辑。
- 轻推计入轮次统计（TurnEnd 的 Rounds），受 `MaxToolRounds` 总量约束——todo 驱动的续跑不是无限循环的第三维度，它仍然住在有界循环里。

### 4.5 Soft 与 Hard 双档

**判据只有一条：屏幕前有没有人。** 有 → Soft（保留"停下来等人"的合法选项）；没有 → Hard（等人 = 死锁，选项没收）。

| 维度 | Soft | Hard |
|---|---|---|
| 注入后模型再停 | 放行 | 再拦，直到 block 上限 |
| 上限 | 1 次 | 3 次 |
| 模型有没有"停"的选项 | 有（第二次停即生效） | 没有 |
| 反馈措辞 | "在等用户输入就直接结束" | "运行无人值守，等待不可行，带着假设继续" |
| 正常出口 | StoppedAfterNudge（健康） | StopCheckGaveUp（受阻告警信号） |
| 本质 | 信息补充：你是不是忘了还有活？ | 行为约束：没人接你的球，停 = 死 |

只用 Soft 的漏洞：无人值守模型学会说"我在等输入"骗放行，任务永远停在决策点。只用 Hard 的代价：desktop 用户在场时，模型被迫瞎选方向，错一步后面全白干。两者缺一不可，且都不可配——档位由宿主形态决定，用户只控制总开关。

**CLI 装配判据（权限策略代理指标，2026-11-27 pi 二轮复审后落地）**：「屏幕前有没有人」在 CLI 侧不引入新的入口类型字段，而是用现成的权限策略做代理——`PermissionPolicy == Default` 意味着必然存在审批应答方（chat 终端 SelectionPrompt / run IPC 宿主应答；"Default 且无宿主启动即快速失败"保证二者必居其一），即有人能接住轻推后的"等输入"；`FullAccess` 跳过所有审批 = 无人值守，不装配。子代理/profile 用 `AgentConfigOverride is null` 排除：子代理经 `template with` 克隆父的 Default 策略，仅凭策略判据会误装配。**有意的不对称**：`chat --permission-policy full_access` 虽有人在终端，语义上"跳过所有审批 = 模型自由发挥"，不装配轻推。判据收敛为纯函数 `AgentFactory.ShouldAssembleStopCheck(enableStopCheck, permissionPolicy, agentConfigOverride, sessionId)`，七行矩阵测试锁定（Cli.Tests/StopCheckAssemblyMatrixTests）。

**Step 1 过渡态**：Step 1 只交付 Soft 档。无人值守裸 run（无宿主 stdin、非 IPC）在 Step 2 之前**不装配任何策略**（`EnableStopCheck` 开启也不装配），保持现状行为——避免"无人值守提前享受 Soft 档"的隐性状态（模型学会"等输入"话术骗放行）。

Hard 档的配套（Step 2）：ask_user 超时降级 UnansweredNote 已有，模型提问超时后系统替它回答"先按假设做"，与 block 机制天然衔接；`StopCheckGaveUp` 必须作为独立收束原因暴露给宿主，受阻不能静默。Claude Code 的 stop hook 事故（`stop_hook_active` 标志缺失导致 50 分钟空转烧光配额，anthropics/claude-code#55754）是上限必配的直接依据。

### 4.6 注入消息投影设计

**system role 直接出局**：Anthropic Messages 的 system 是请求顶层参数，中途 system 在协议上无法表达；Gemini `systemInstruction` 同为独立字段；OpenAI 兼容端点中途 system 行为不一致。user role 是唯一全 adapter 统一路径。

**模型看到什么**（LLM 投影层）：

```
role = user
content = <system-reminder>
Your current turn is about to end, but the todo list still contains 2 unfinished item(s):
- [in_progress] ...
- [pending] ...
Your tools remain fully available in this turn - use them now if work remains. A failing tool call is a tool error to retry or report, not a reason to conclude that tools are unavailable.
If you are waiting for user input or confirmation, stop here and ask. Do not push ahead on a decision that belongs to the user - pausing to ask is a correct outcome, and the unfinished items stay recorded for the next turn.
If actionable work remains and nothing needs the user, continue working on it now. Do not mark unfinished items as completed just to end the turn.
</system-reminder>
```

措辞演进（2026-12-09，#52 变体 2）：初版 `Your session is about to end` + 无条件 `continue now` 在 glm-5.3-flash 上诱导出"虚构工具禁令 + 收尾装死"（连续 6 轮声称环境禁止调工具，`StoppedAfterNudge` 放行）。现行措辞三处对症：`turn` 锚定轮次边界、显式声明工具可用并对失败归因（工具调用失败 ≠ 工具不可用）、"停下问"升级为显式合法出口。

选 `<system-reminder>` XML 标签：Anthropic 系对 XML 标签有训练偏置（官方 prompt 文档推荐、Claude Code 大规模验证）；对 OpenAI/Gemini 系是中性标记文本。配套：`core-instructions.txt` 加一条"不要在回复中输出 `<system-reminder>` 标签"（Claude Code 实测过模型模仿该格式）。不采用 Hermes 的"append 到最近 tool result"方案——它让工具真实输出与系统注入混在同一 content，污染审计面与脱敏管线。

**系统存什么**（领域/存储层）：`Message` 新增来源概念（`Source`，枚举起步：`User` / `SystemInjection`），存储投影（`MessageRecord`）保留；**LLM 投影（`ToLlmMessage`）丢弃标记、只输出带标签的 user content**；渲染层（CLI 时间线 / desktop 卡片）识别 `SystemInjection` → 灰色 system note 行，**绝不渲染成元培说的话**。归属说明：`Message` 位于 InsightaAI.LLM 抽象层，`Source` 是 Agent 领域语义但随 `Message` 落在 LLM 层——与 `Details` / `ToolResultState` 先例同族（领域扩展类型已在 LLM 层落地的既有模式），不另设映射层。

**注入的两种模式**（统一管线必须区分）：

| 模式 | 入历史 | 落 MessageRecord | 归属实例 |
|---|---|---|---|
| `RequestProjection` | ❌ 仅请求投影 | ❌ | 收尾管线指令（截断续写 / 空文本重试） |
| `History` | ✅ | ✅ | stop 轻推（本设计）、未来 inbox 消息 / steer |

stop 轻推必须是 `History` 模式（模型要在后续轮次看到它，渲染层要分流显示）。max-rounds 收尾 prompt **不迁移进任何模式（2026-12-14 定稿）**：它是最终请求而非机制注入，见 §4.10 定稿记录。

**交替约束**：stop 判定注入时机在 assistant 消息入历史之后（`AgentLoop.cs:246` 已 `AddMessageAsync`），末尾是 assistant，插入 user 消息交替天然正确。未来 steer/round 边界注入时末尾可能是 tool result（Anthropic 协议中 tool result 属于 user 消息）→ 投影层遇末尾同 role 时**合并 content blocks 而非新开消息**，此原则现在锁定，实现在 inbox 线。

**成本与压缩**：轻推请求的 prompt 前缀 = 上一轮请求前缀 + 刚产生的 assistant 输出，prefix cache 命中到 assistant 边界，增量只有 assistant 消息 + 标签文本；注入消息是普通 user 消息，三级压缩一视同仁，无需特判。残余风险（已知并接受）：SessionMemoryCompact 的 Anchored Summary 与会话记忆会把注入文本当普通 user 内容纳入摘要——**管线对单条 Feedback 设长度上限（300 字符，超出截断）**，把污染面压到最小。

**统一注入管线**：原计划把 `HandleMaxRoundsExceededAsync` 的手动快照注入（`snapshot.Add(Message.FromUser(prompt))`）迁移进同一管线（`RequestProjection` 模式），**2026-12-14 定稿取消**——收尾 prompt 是"最终请求"而非机制注入（见 §4.10 定稿记录），裸 `FromUser` 即正确形态。**范围切割**：输出收尾管线（`FinalizeTextResponseAsync` 的续写/重试指令）与收尾循环强耦合且生命周期极短，Step 1 **不迁移**，留待后续顺手正规化。

**desktop / LAN 发布时序**：内核落地后 messages.jsonl 即会出现 `Source=SystemInjection` 的 user 消息，而 desktop 回放与 LAN 种子**直读 messages.jsonl**。约束：desktop 渲染分流（按 Source 或 content 前缀兜底）必须与内核同批或先行上线；窗口期内旧版 desktop 的容错预期 = 不崩溃（未知字段忽略）但注入消息会被误渲染为用户气泡——验收清单含此项核对。

**Source 的语义约束：null 即用户（2026-11-27 实弹验收后补强）**

`MessageSource.User` 是显式占位成员，**无赋值点**：普通用户输入的 `Source` 恒为 null。三层行为：

| 层 | 用户消息 | 注入消息 |
|---|---|---|
| 领域（`Message.Source`） | null | `SystemInjection` |
| 存储投影（`MessageRecord.Source`） | null | `"system_injection"` |
| messages.jsonl | **无 `source` 键**（`WhenWritingNull`） | `"source":"system_injection"` |

设计理由：① 存量兼容——null 不落盘保证常规消息与全部旧会话逐字节一致；② 缺省安全——新消费方不认识 source 时把 null 当用户是最安全假设；③ 开放扩展——未来 inbox（subagent 回报 / cron / webhook）归 null 或新值均可，不被迫表态。

**禁止事项**（读写两侧投影不对称是陷阱根源）：

- 不得给用户消息赋 `MessageSource.User`：写投影 `_ => null` 兜底会静默吞掉——无效果纯噪音；
- 不得只改写投影输出 `"user"`：读投影是精确匹配 `== "system_injection"`，读回变 null，往返不守恒——任何 `Source == User` 判断在 resume 后集体失效且无从排查；
- 不得读写两侧同改 `"user"`：与存量会话产生不可弥合的新老分裂（存量 jsonl 永不重写、读回恒 null），且 desktop「非 null 即系统消息」的保守写法会把全部用户气泡误渲染为 system note。

**消费方判定三分法**：`source` 缺失/null → 用户气泡；`"system_injection"` → 灰色 system note；**其他任何值 → 按各自来源渲染，禁止落进用户气泡兜底**。未来新增机制来源 = 新枚举成员 + 新字符串字面量（读写投影各加一个分支），永不复用 `User`。

### 4.7 事件契约：收束原因细化

`AgentResult`（`AgentTurnEndEvent.Result`，与 `Status` / `WasTruncated` 同族）新增收束原因字段（宿主编排的抓手，desktop 经 `agentTurnEnd.result.*` 读取）：

| 值 | 含义 |
|---|---|
| `Natural` | 无策略拒绝，自然结束 |
| `StoppedAfterNudge` | 轻推后模型仍选择停（大概率在等输入） |
| `MaxRounds` | 撞上限强制收尾（现状行为保持） |
| `MaxRoundsUnfinished` | 撞上限且有策略拒绝记录（"还有 3 项待办，继续跑？"的依据） |
| `StopCheckGaveUp` | Hard 档连续 block 后放弃（受阻告警） |

配套可选字段 `UnfinishedSummary`（策略拒绝时的一句话摘要，如 "todo: 2 pending"），供宿主展示，不猜具体来源。

### 4.8 TodoStopPolicy：首策略

- **状态源**：经构造注入的 todo 存储抽象读取（复用 `SessionTodoStore` 的读取面），策略不直接碰文件路径。
- **拒绝条件**：存在 `pending` 或 `in_progress` 项。
- **Soft 反馈措辞**：见 §4.6 模板——信息补充语义，把"是否该停"的判断权留给模型（它自己最清楚是不是在等输入）。三条措辞要点：列出未完成项（恢复注意力窗口）；显式豁免"等输入"情形；显式禁止"为结束而标 completed"。
- **诚实边界**：todo 由模型自写自标，判定是弱判定——防遗忘、不防偷懒（模型先清空清单再停，系统无从分辨）。强判定（done criteria 外部验证）属 Goal/无人值守线，不在本设计。
- **Metric**：轻推触发次数埋点（按 turn 计数），实弹后看频率校准——若高频触发说明模型假停严重，再考虑收紧措辞或提高上限。
- **Hard 措辞产出方**：策略自己按 `StopEvaluationContext` 携带的档位分支产出（策略知道自己的领域语义，管线只做合并，不覆盖措辞）——Step 2 交付。

### 4.9 防御边界与不做清单

| 项 | 处置 | 理由 |
|---|---|---|
| Goal 进 turn 级 gate | **不做** | AutoGPT 失败模式：远期意图队列永不为空 → 永不终止、成本失控 |
| Goal 机制本体 | 不在本设计 | 方向注入（Layer 4 recitation）+ 宿主级调度 + done criteria，独立立项 |
| stuck detection（语义重复检测） | 正交护栏，独立做 | 防"模型跑偏空转"，与"模型想停"方向相反；OpenHands StuckDetector 为参照（语义级重复 ≥ 阈值判卡死），且其已知误报（合法等待被误杀）要求宽松阈值 |
| inbox 策略与管道 | Step 3 | `InboxStopPolicy` 实现同一接口；管道协议、防环（LoopGuard 复用）、idle 唤醒哲学门见 survey §4.8 / §5 决策清单 |
| chat 硬拦截 | **不做** | 人在环时"停下等输入"是正确行为，Hard 只属无人值守档 |
| finish 工具（显式完成信号） | **不做** | 改变所有既有会话行为；"无工具调用"在人在环场景的汇报/提问语义反而是想要的；弱判定+轻推已覆盖主要泄漏 |
| 会话级开关覆盖 | **不做**（元培拍板） | 配置面冻结为全局一个开关；细粒度控制走宿主装配 |

### 4.10 分步实施

**Step 1：骨架 + TodoStopPolicy（Soft 档）——✅ 已落地（76890b4，2026-11-27）**

落地偏差记录（pi 二轮复审 + 文档同步）：装配判据按 §4.5 补段落地为权限策略代理指标；**第 5 项（HandleMaxRoundsExceededAsync 迁移统一管线）切割到后续**——收尾 prompt 仍走裸 FromUser，`CreateProjectionInjection` 注释不得超前实现；其余 5 项全部落地，Agent.Tests 593 / Cli.Tests 254 全绿。

**第 5 项定稿（2026-12-14，元培拍板）：取消迁移，收尾 prompt 永久保持裸 `FromUser`**。理由：收尾 prompt 语义是框架的"最终请求"（步数用完 → 停止干活、总结现状），与 `SystemInjection` 注入（系统提醒**继续工作**）方向相反；套上 system-reminder 轻推形态会让模型在"系统在催我干活"的语境里把收尾误读为又一次轻推，偏向进展汇报而非干净收尾。`Tools=[] + ToolChoice=None` 兜底硬约束，但消息形态不应与硬约束语义打架。`stopPipeline` 参数保留——Step 2 在收尾路径尾部用它区分 `MaxRounds` / `MaxRoundsUnfinished`。实施：fix/max-rounds-final-request 分支（代码对齐 + 本节定稿 + Step 1 清单第 5 项标注取消）。

**Step 1：骨架 + TodoStopPolicy（Soft 档）——本设计主体**

1. `IStopDecisionPolicy` / `StopDecision` / `StopEvaluationContext`（含 SessionId）+ 管线（合并、上限、模式、fail-open），默认策略空集合 = 行为零变化；
2. `TodoStopPolicy`（Soft 措辞）+ todo 存储抽象注入；
3. `Message.Source` 领域扩展 + 存储投影 + LLM 投影丢弃规则 + CLI 渲染分流（desktop 渲染分流为 desktop 仓同步项，见 §4.6 发布时序）；`<system-reminder>` 包裹规则；`core-instructions.txt` 防模仿补丁；
4. `AgentResult` 收束原因 + `UnfinishedSummary`；
5. ~~`HandleMaxRoundsExceededAsync` 手动快照注入迁移到统一管线（`RequestProjection` 模式，行为不变）~~——**2026-12-14 定稿取消**，收尾 prompt 永久保持裸 `FromUser`，见上方定稿记录；
6. `AgentConfig.EnableStopCheck` + `AgentFactory` 装配（chat / desktop IPC → Soft；裸 run 在 Step 2 前不装配策略，见 §4.5 过渡态）+ 计数埋点。

**Step 2：Hard 档（无人值守）**

1. Hard 措辞与 block 循环、`MaxStopHookBlocks`、`StopCheckGaveUp`；
2. run 协议档位判定（无宿主 stdin → Hard）；
3. 与 UnansweredNote 降级的衔接验证。

**Step 3：inbox 线（另立设计，契约已锁定）**

`InboxStopPolicy` 实现同一接口直接插入；管道、唤醒、防环见 cross-session-collaboration-survey §4.8 与其 §5 决策清单。

### 4.11 测试与验收

- 管线单测：合并语义（多策略拒绝 → 单条合并消息）、上限行为（Soft 1 次放行 / Hard 3 次 GaveUp）、模式分派（档位驱动行为、Severity 不参与裁决）、最后一轮跳过轻推、策略异常 fail-open、Feedback null 兜底、策略空集合零变化；
- TodoStopPolicy 单测：pending/in_progress 拒绝、全 completed 放行、空清单放行；
- 投影测试：`<system-reminder>` 包裹与 Source 丢弃、`MessageRecord` 往返保 Source、交替约束（stop 时机插入后消息序列合法）、Feedback 超长截断（300 字符上限）；
- 实弹验收：chat 开启开关 → 人为制造"todo 有 pending 模型想停"场景 → 观察轻推注入、模型续跑、StoppedAfterNudge 出口；desktop 复测渲染分流（system note 不显示为用户消息）+ **RoundEnd(false)→RoundStart 新序列的 reducer/回放容忍度核对**（轻推被拒后出现无工具调用的 RoundEnd 后接续轮，desktop 事件流需容忍该形态）；
- 回归：全量测试绿 + `dotnet format` 门禁通过（lint-insighta.ps1）。

## 5. 参考

- Anthropic — Effective harnesses for long-running agents（"看到进展就宣布完成"失败模式、stop hook 拦截模型停止的实践）：https://www.anthropic.com/research/effective-harnesses-for-long-running-agents
- Anthropic — Enabling Claude Code to work more autonomously（Stop hook / 生命周期 hook）：https://www.anthropic.com/news/enabling-claude-code-to-work-more-autonomously
- Claude Code Stop hook 无限循环事故（block 上限必配的反例）：https://github.com/anthropics/claude-code/issues/55754
- OpenHands — Stuck Detector（语义重复检测，含已知误报）：https://docs.openhands.dev/sdk/guides/agent-stuck-detector
- OpenAI Agents SDK — Running agents（max_turns 与 final output 终止）：https://openai.github.io/openai-agents-python/running_agents
- Manus — Context Engineering for AI Agents（recitation 对抗长循环漂移）：https://manus.im/blog/Context-Engineering-for-AI-Agents-Lessons-from-Building-Manus
- AutoGPT / BabyAGI 失控教训（任务队列无界 → 成本失控）：https://promptabcd.com/blog/autogpt-babyagi-and-what-they-taught-us
- 内部：[cross-session-collaboration-survey.md](../references/cross-session-collaboration-survey.md)（六家两态唤醒调研、七条不变量、§4.8 纵向信箱与 idle 唤醒哲学门）
- 内部：[agent-security-design.md](../security/agent-security-design.md)（安全策略分层，stop 判定不绕过 SecurityPolicyHook）
