# 主流开源 Agent 框架的动态 Subagent 设计调研

> 状态：调研完成（2026-11-18，两路 researcher 并行，官方文档 + GitHub 源码查证）
> 动机：Insighta 已有预定义 subagent（catalog 持久化 + 工具白名单），Orchestrator DAG 节点目前只能引用预定义团队成员；目标是「规划器输出 DAG，每个节点是临时定义的 subagent」，需要主流框架的参照系。
> 关联：[agent-invocation-design.md](../architecture/agent-invocation-design.md)（子代理核心架构）、[percho-subagent-analysis.md](percho-subagent-analysis.md)（编码类 agent 五方对比）、[third-party-agent-subagent-assessment.md](third-party-agent-subagent-assessment.md)（外部引擎集成）、TODO #44
> 覆盖框架：LangGraph、Microsoft Agent Framework / AutoGen（Magentic-One）、Google ADK、CrewAI、CAMEL Workforce、MetaGPT、OpenAI Agents SDK、smolagents、Agno

## 0. 结论（TL;DR）

**主流共识是「LLM 只路由，不创建」**：agent 实例由开发者代码创建，编排器 LLM 运行时只决定「派给谁 + 说什么」，不决定「agent 长什么样」。动态性体现在调度分配与 fan-out 实例数，而非 agent 规格本身。

- **唯一官方实现「LLM 生成规格 → 运行时实例化」的是 CAMEL Workforce**：coordinator LLM 按 `WorkerConf` schema（description/role/sys_msg 三字段）输出结构化规格，clone 模板 agent + 换 system prompt 实例化。但触发点是**失败恢复**（`CREATE_WORKER` 策略），不是主规划路径。
- **形态上最接近的是 OpenAI Agents SDK**：agent 是轻量值对象，运行时构造是一等公民，`clone()` 官方支持模板派生，官方文档认可「LLM 结构化输出 → 代码编排」模式——但无内建 planner 循环。
- **没有任何主流框架做成「规划器输出 DAG、每节点全新 spec」的完整闭环**。Insighta 若做，是超出主流的差异化推进；规格校验、能力裁剪、临时实例状态隔离的安全边界需要自己立规矩。
- 对 Insighta 的直接启示：`SubagentDefinition` 的 source-neutral 设计（"A catalog may persist it, while a DAG may provide one inline"）已预留内联形态；建议按「模板+覆盖 → Send 式 fan-out → 全内联规格 + 失败恢复建 worker」三档推进（§11）。

## 1. LangGraph（langchain-ai/langgraph）

**A. 定义形态**：代码 callable 或编译图。`create_react_agent(model, tools=[...], name=..., prompt=...)` 返回的 `CompiledGraph` 可直接 `add_node` 嵌入父图；节点签名 `def node(state: State) -> dict | Command`。无 JSON/YAML 规格。

**B. 谁创建**：开发者。Supervisor 模式给 supervisor 绑定 `create_handoff_tool("search_agent")` 类工具，LLM 通过工具调用选择路由目标——目标必须预先存在。**无官方「LLM 输出规格 → 动态 create_react_agent」示例**；节点是任意 Python 函数，理论上可在节点内现场构造（推断，非官方模式）。

**C. 工具分配**：创建时静态绑定 `tools=[...]`；无 LLM 自选工具机制。human-in-the-loop 走 `interrupt_before`。

**D. 生命周期**：agent 无状态；状态在图 state + checkpointer（`MemorySaver`/Postgres），按 `thread_id` 持久化。身份即节点名，无「临时 agent id」概念；每次 invoke 即一次临时执行实例。

**E. 图表达与动态性 ⭐**：拓扑 `compile()` 后固定，运行中不能加节点。**Send API 提供等价动态性**——固定节点 × 运行时 N 份实例：

```python
def orchestrator(state):
    # LLM 在运行时决定任务列表，长度不定
    return [Send("worker", {"task": t}) for t in state["tasks"]]

workflow.add_conditional_edges("orchestrator", orchestrator, ["worker"])
```

每个 `Send(node_name, arg)` 生成一次独立 payload 的节点调用（并发），实现 map-reduce / orchestrator-worker。replan 不改图：节点返回 `Command(update=..., goto=...)` 改路由，或循环回 orchestrator 重新规划。subgraph 可嵌套，父子图各自 checkpointer。

来源：[Graph API overview](https://docs.langchain.com/oss/python/langgraph/graph-api)、[create_react_agent 参考](https://reference.langchain.com/python/langgraph.prebuilt/chat_agent_executor/create_react_agent)、[supervisor 示例（issue #5633）](https://github.com/langchain-ai/langgraph/issues/5633)

## 2. Microsoft Agent Framework / AutoGen（Magentic-One）

**演进关系**：AutoGen 的 Magentic-One 编排思想被移植进 Agent Framework 的 Magentic orchestration（MS Learn 明确："designed based on the Magentic-One system invented by AutoGen"）；AutoGen 仍是独立活跃项目。

**A. 定义形态**：代码对象 `AIAgent`，事实上的规格字段 = name + description + instructions + tools（C# 官方示例）：

```csharp
AIAgent coderAgent = projectClient.AsAIAgent(
    deploymentName,
    name: "CoderAgent",
    description: "A helpful assistant that writes and executes code...",
    instructions: "You solve quantitative questions by writing and running code...",
    tools: [new HostedCodeInterpreterTool()]);
```

无官方 JSON/YAML 规格序列化机制（未查到，不下存在性结论）。

**B. 谁创建**：开发者。Magentic-One 双循环：外循环 **Task Ledger**（事实、猜测、计划），内循环 **Progress Ledger**，每步回答五问，其中两问是「哪个 agent 下一步发言」「给这个成员什么指令/问题」。**LLM 输出的是「选谁 + 指令文本」，不是 agent 规格**。停滞时更新 Task Ledger 重写计划——replan ≠ 新建 agent。

**C. 工具分配**：静态绑定。官方自述 Magentic 编排预期固定团队："it is untested how well the Magentic orchestration will perform outside of the original Magentic-One design"。

**D. 生命周期**：无临时 agent 概念；状态由 workflow 对话历史承载（checkpoint 可选）。

**E. 编排**：五种编排 Sequential / Concurrent / Handoff / Group Chat / Magentic，另有 DAG 式 Workflows 引擎。GroupChat 动态 speaker 选择（`selection_func` 可以是代码函数或 LLM orchestrator）；Handoff 自动为每个 participant 注册 `transfer_to_<agent>` 工具。**Magentic/GroupChat 不是图拓扑而是对话流 + ledger**——每步重新决定谁执行，动态性强于静态 DAG，代价是不可静态可视化/验证。启示：动态分配与静态 DAG 可分层共存（DAG 定骨架，节点内 ledger 式分派）。

来源：[Magentic-One 论文](https://arxiv.org/html/2411.04468v1)、[MS Research 文章](https://www.microsoft.com/en-us/research/articles/magentic-one-a-generalist-multi-agent-system-for-solving-complex-tasks)、[AF Magentic](https://learn.microsoft.com/en-us/agent-framework/workflows/orchestrations/magentic)、[AF 编排总览](https://learn.microsoft.com/en-us/agent-framework/workflows/orchestrations)、[Group Chat](https://learn.microsoft.com/en-us/agent-framework/workflows/orchestrations/group-chat)、[Handoff](https://learn.microsoft.com/en-us/agent-framework/workflows/orchestrations/handoff)、[AutoGen Magentic-One](https://microsoft.github.io/autogen/stable//user-guide/agentchat-user-guide/magentic-one.html)

## 3. Google ADK（google/adk-python）

**A. 定义形态**：代码对象。四类内置：`LlmAgent`（LLM 驱动）、`SequentialAgent`/`ParallelAgent`/`LoopAgent`（确定性工作流）、自定义 `BaseAgent`。ADK 2.0 起 BaseAgent 自定义工作流被官方标记为被 graph-based / dynamic workflows 取代。YAML/config 定义方向有提及但**本次未查证原文，不作为论断**。

**B. 谁创建**：开发者。Agent Transfer：LLM 生成 `transfer_to_agent(agent_name='target')`，AutoFlow 拦截并经 `root_agent.find_agent()` 切换执行焦点；目标须预定义。**`sub_agents` 列表初始化时固定，运行时不增减**——官方 discussion #3392 明确确认。

**C. 工具分配**：静态绑定；`AgentTool` 可把子 agent 显式当工具调。

**D. 生命周期**：静态 agent 树（root_agent + sub_agents 层级）；`ctx.session.state` 跨步骤共享/持久化。transfer 是真实移交控制权，不自动返回。

**E. 图表达与动态性 ⭐**：ADK 2.0 **Dynamic Workflows** 是最激进的方案——彻底放弃图结构，用宿主语言控制流：

```python
@node(rerun_on_resume=True)
async def my_workflow(ctx: Context, node_input: str) -> str:
    result = await ctx.run_node(my_node, node_input="hello")
    return result

root_agent = Workflow(name="root_agent", edges=[("START", my_workflow)])
```

节点即函数，`ctx.run_node(...)` 可调任意节点，路由就是普通 Python（while/条件/递归）；理论上可在 orchestrator 节点里现场构造 `LlmAgent(...)` 再调用（推断，无官方示例）。自带自动 checkpointing（resume 时跳过已成功子节点）。官方列出的 "Dynamic Agent Selection" 选的仍是**已定义的** sub-agent。

来源：[ADK Custom Agents](https://adk.dev/agents/custom-agents/)、[ADK Dynamic Workflows](https://adk.dev/graphs/dynamic/)、[discussion #3392](https://github.com/google/adk-python/discussions/3392)、[Google Cloud Blog](https://cloud.google.com/blog/topics/developers-practitioners/building-collaborative-ai-a-developers-guide-to-multi-agent-systems-with-adk)

## 4. CrewAI（crewAIInc/crewAI）

**A. 定义形态**：纯代码对象（pydantic 模型）：

```python
Agent(role='Researcher', goal='Conduct in-depth analysis',
      backstory='Experienced data analyst...',
      tools=[...], allow_delegation=False)
```

**B. 谁创建**：开发者。hierarchical 模式 manager LLM **只委派和验收，不创建新 agent**：委派经注入的 delegation 工具实现（源码 `AgentTools(agents=self.agents).tools()` + `allow_delegation=True`），工具调用内部「为指定 agent 创建 Task 并同步执行」；manager 自带工具会被清空并警告。无官方「LLM 生成 Agent 规格」API；社区运行时直接 `Agent(...)` 构造是普通 Python 行为，不是框架特性。

**C. 工具分配**：静态绑定，agent 级 + task 级两层白名单；官方强制 manager 不带工具。

**D. 生命周期**：成员持久存在于 Crew；委派 Task 是临时对象，执行完结果作为 tool observation 返回 manager，无子 agent id/持久化。

**E. 编排**：hierarchical = 隐式 manager 调度，无显式 DAG；`planning=True` 只是执行前 LLM 生成计划改写 task 描述。**Flow** 是事件状态机（`@start`/`@listen`/`router`），可条件路由、可持久化 state，是 CrewAI 最接近显式图编排的层——但节点是方法/Crew，不支持运行时增删节点 replan。

来源：[Hierarchical Process](https://docs.crewai.com/en/learn/hierarchical-process)、[源码拆解](https://doc.holiday/library/crewai/the-hierarchical-process)、[Flows](https://docs.crewai.com/en/concepts/flows)## 5. CAMEL Workforce（camel-ai/camel）⭐ 最直接相关

**A. 定义形态**：数据规格 + 模板 agent。动态创建时 coordinator LLM 按 `WorkerConf` schema 输出结构化规格（master 分支源码 `camel/societies/workforce/workforce.py`）：

```python
# _create_worker_node_for_task
response = self.coordinator_agent.step(
    str(CREATE_NODE_PROMPT.format(content=task.content,
        child_nodes_info=self._get_child_nodes_info(), ...)),
    response_format=WorkerConf)   # WorkerConf = dataclass(description, role, sys_msg)
new_agent = await self._create_new_agent(role, sys_msg)
# _create_new_agent: self.new_worker_agent.clone(with_memory=False) 再换 system msg
```

**B. 谁创建**：**全调研唯一官方实现的「协调 LLM 生成 worker 规格 → 运行时实例化」**，触发点是任务失败恢复而非主规划路径。失败恢复策略枚举 `RecoveryStrategy`：`RETRY / REPLAN / REASSIGN / DECOMPOSE / CREATE_WORKER`——LLM 决定用哪种，`CREATE_WORKER` 新建 worker 并把任务 post 给它（`workforce.py:2014-2019`）。日常主路径：Task agent 分解任务（可流式）→ coordinator agent 按各 worker 的 description + 工具集分配。

**C. 工具分配**：静态绑定。动态新建 worker 只继承模板 agent 的工具 + LLM 生成的 role/sys_msg，**LLM 不自选工具**。

**D. 生命周期**：新 worker 加入 `_children` 后存活于本次 Workforce 会话，有 `node_id`，可被后续任务再次分配（`_assignees[task.id] = new_worker`）；`WorkforceSnapshot`（main_task/pending/completed/dependencies/assignees）支持暂停恢复，但**无 worker 规格写文件的持久化**，会话结束随 Workforce 销毁。`use_agent_pool`：每 worker 最多 10 个克隆池优化并发。

**E. 编排**：Task 自带 `dependencies`，TaskChannel（异步生产者-消费者队列）调度 DAG；支持运行中 pause/追加任务/失败 replan（改写任务内容）/reassign（换 worker）。**与 Insighta 目标最接近的参考架构**。

来源：[workforce.py](https://github.com/camel-ai/camel/blob/master/camel/societies/workforce/workforce.py)、[官方博客](https://www.camel-ai.org/blogs/multi-agent-system-workforce-module)、[single_agent_worker.py](https://github.com/camel-ai/camel/blob/master/camel/societies/workforce/single_agent_worker.py)

## 6. MetaGPT（FoundationAgents/MetaGPT）

**A. 定义形态**：`Role` 是 pydantic BaseModel（`actions: list[SerializeAsAny[Action]]`），理论可序列化，但无官方「规格 JSON 化/文件化」API（源码推断）。标准用法 = 代码子类 + 预定义 Action（SOP）。

**B. 谁创建**：**无官方「LLM 动态生成新 Role」机制**。动态化体现在两个层面：
- **RoleZero / DI 模式**：抛弃固定 SOP，think-act 循环 + LLM 输出 JSON 命令（Editor/Browser/Terminal/Plan）+ `BM25ToolRecommender` 动态推荐工具。TeamLeader、Engineer2、DataAnalyst 都是 RoleZero 特化。
- **MGX TeamLeader**：经环境消息给预定义成员派任务，行为计划 LLM 现场生成（Plan 组件可中途改任务列表 = 事实上的 replan）。

**C. 工具分配**：ToolRecommender 按上下文从注册表动态推荐，但可选范围仍是初始化传入的 `tools` 列表——「动态子集」而非自由造工具。

**D. 生命周期**：成员持久；RoleZero Planner 任务级持久化，长期记忆可选（向量库）；临时实例无独立 id/快照。

**E. 编排**：标准 Team = 预定义 SOP 流水线（发布/订阅消息环境）；RoleZero/DI = LLM 现场规划任务列表并跟踪，可中途改 plan。无显式 DAG 编排器。

来源：[role.py](https://github.com/geekan/MetaGPT/blob/main/metagpt/roles/role.py)、[DeepWiki: RoleZero](https://deepwiki.com/FoundationAgents/MetaGPT/4-dynamic-agent-system-(rolezero))

## 7. OpenAI Agents SDK（openai/openai-agents-python）

**A. 定义形态**：轻量数据类，**运行时构造是官方一等公民**：

```python
agent = Agent(name="Assistant", instructions="...", tools=[...], handoffs=[...])
# instructions 可以是函数 → 动态 prompt
def dynamic_instructions(ctx, agent) -> str:
    return f"The user's name is {ctx.name}. Be extra friendly!"
```

**B. 谁创建**：SDK 无内建「planner 生成 agent」组件，但**官方文档明确把「LLM 结构化输出决定编排」列为推荐模式**："Using structured outputs to generate well formed data that you can inspect with your code… then pick the next agent based on the category"。Agent 构造成本几乎为零，「LLM 输出 JSON → 代码 `Agent(**spec)`」是最自然的官方认可路径（推断；SDK 不内置该循环）。`agent.clone(instructions=...)` 官方支持派生变体——适合「模板 + 动态改写」。

**C. 工具分配**：静态绑定 `tools`；两种委派形态：**handoff** = 移交控制权（底层 transfer_to_xxx 工具），**as_tool** = 经理保留控制权、子 agent 完成有界子任务后返回。能力边界 = 构造时 tools + guardrails。

**D. 生命周期**：agent 是值对象，无框架级持久成员/仓库；会话持久化靠 `Sessions`（对话记忆层）。委派产生的子 agent 用完即弃。

**E. 编排**：LLM 编排（handoff/as_tool）或代码编排（链式、`asyncio.gather` 并行、evaluator 循环）。无内建 DAG/replan，代码层自写。**若 DAG 编排器在自己手上，这个形态（轻量数据类 + as_tool + 函数式 instructions + clone）最容易移植到 C#**。

来源：[Agents](https://openai.github.io/openai-agents-python/agents/)、[Agent orchestration](https://openai.github.io/openai-agents-python/multi_agent/)、[Cloning](https://openai.github.io/openai-agents-python/agents/#cloningcopying-agents)

## 8. smolagents / Agno（简记）

- **smolagents**：`ManagedAgent(agent=..., name=..., description=...)` 把任意 agent 包装成 manager 可调用的工具，description 进 manager 系统提示。纯预定义静态注册；manager 是 CodeAgent，委派逻辑可条件/循环驱动，但无动态建 agent 机制。来源：[官方 guided tour](https://smolagents.org/docs/agents-guided-tour)
- **Agno**：Team 四模式 coordinate/route/broadcast/tasks。值得注意的钩子：**成员可由 callable factory 提供、运行时解析**（官方明确 "Members can also be provided by callable factories and resolved at run time"）——为「运行时才决定成员是谁」留了口子，但 factory 逻辑是开发者写的，不是 LLM 生成规格。来源：[Teams overview](https://docs.agno.com/teams/overview)、[Delegation](https://docs.agno.com/teams/delegation)

## 9. 横向对比表

| 框架 | 定义形态 | LLM 规划→建 agent | 工具分配 | 生命周期/身份 | 编排/依赖表达 | replan |
|---|---|---|---|---|---|---|
| LangGraph | 代码 callable / 编译图 | ❌（节点内可自行实现） | 静态绑定 | 无状态；图 state + checkpointer（thread_id） | 拓扑编译后固定；**Send 动态 fan-out**；subgraph 嵌套 | Command 改路由 / 循环回 orchestrator |
| MS AF / AutoGen | 代码对象 AIAgent，无官方序列化规格 | ❌（Magentic 输出「选谁+指令」） | 静态绑定 | 固定团队预期；对话历史承载状态 | 五种编排 + DAG Workflows；ledger 式逐步分派 | ✅ 重写 Task Ledger |
| Google ADK | 代码对象；静态 agent 树 | ❌（sub_agents 初始化固定，官方确认） | 静态绑定；AgentTool | session.state 持久化 | 图静态；2.0 Dynamic Workflows 用代码控制流取代图 | 代码控制流自由 replan |
| CrewAI | 代码对象 Agent(role,goal,backstory) | ❌（manager 只委派） | 静态白名单（agent/task 两级） | 持久成员；委派 Task 用完即弃 | 隐式 manager 调度；Flow 事件状态机 | ❌（planning=True 仅执行前改写） |
| **CAMEL Workforce** | 代码对象 + **WorkerConf 数据规格** | ✅ **唯一官方实现**（失败恢复触发） | 静态绑定（clone 模板工具） | 新 worker 有 node_id、会话内存活；WorkforceSnapshot 可恢复 | Task.dependencies + TaskChannel 异步 DAG | ✅ RETRY/REPLAN/REASSIGN/DECOMPOSE/CREATE_WORKER |
| MetaGPT | pydantic Role（可序列化但无官方规格 API） | ❌（RoleZero 是动态行为非动态建角色） | ToolRecommender 动态子集 | 持久成员；Plan 任务级持久 | SOP 流水线 + 发布订阅环境 | ✅ RoleZero Planner 中途改任务列表 |
| OpenAI Agents SDK | 轻量值对象，运行时构造一等公民 | 半✅（官方认可 LLM 结构化输出→代码编排；clone 支持） | 静态绑定 + guardrails | 值对象无仓库；Sessions 只持久对话 | handoff / as_tool / 代码编排；无内建 DAG | 代码层自写 |
| smolagents | ManagedAgent 包装 | ❌ 静态注册 | 静态 | 值对象 | CodeAgent 代码驱动委派 | 隐式 |
| Agno | 代码对象；成员可 callable factory | 半✅（factory 钩子，开发者写逻辑） | 静态 | Team 会话内 | 四模式；tasks 任务循环 | tasks 循环至完成 |

## 10. 设计共识（三个值得抄的结论）

1. **规格与实例分离，规格收敛为小 schema。** CAMEL `WorkerConf` 只有 description/role/sys_msg 三字段；实例化 = clone 模板 + 换 system prompt，工具沿用模板。OpenAI SDK 同构（name/instructions/tools 值对象 + clone）。规划器擅长输出的是**规格数据**，实例生命周期归运行时管。所有框架一致地把「agent 规格」（可序列化）与「agent 执行实例」（有状态运行）分开。
2. **能力边界全部是创建时静态白名单，没有一家让 LLM 自由造工具。** 动态 spec 的工具只能从预注册池里「引用」。对 Insighta：动态定义走同一个正向投影（`toolNames ∩ hostPool − 委派族`），「只能收紧」原则原样适用，安全面零新增。
3. **replan 的主流语义是改计划，不是改图。** Magentic 重写 ledger、CrewAI 改写 task、MetaGPT 改任务列表、LangGraph Command 改路由。唯一例外是 CAMEL 五级失败恢复策略集——它证明运行时增节点可行，且把「动态建 agent」放在**恢复路径**而非主路径，是更稳健的切入点。

另一个正交区分：**动态 fan-out ≠ 动态规格**。LangGraph Send 证明「拓扑固定 + 实例数运行时决定」已能满足 map-reduce；很多任务只需要动态实例数，不需要动态规格。两者应作为独立的轴设计。

## 11. 映射到 Insighta

### 11.1 现状与契约预留

- `SubagentDefinition` 注释已预留内联形态："A catalog may persist it, while a DAG may provide one inline"——source-neutral 设计当初就 anticipated 了动态定义。
- 正向投影 `CreateSubagentToolPool`（toolNames ∩ hostPool − 委派族）对动态定义同样适用，深度限 1 由结构保证。
- 子会话独立存储（messages.jsonl + artifact + permissions.json）给临时 agent 提供了执行痕迹持久化——**这点强于多数框架**（CAMEL 临时 worker 连规格持久化都没有）。
- 缺口：`AgentNode` 只认 `AgentId` 引用 Team 名册（现有 `SystemPrompt`/`ToolNames` 覆盖已是「模板+改写」半成品）；`TaskPlanner` 输出 schema 无 per-node 规格；临时定义的生命周期归属未定义。

### 11.2 三档推进建议

| 档 | 能力 | 参照 | 新增面 |
|---|---|---|---|
| **档 1：模板 + 覆盖**（clone 语义） | 规划器选预定义 base，覆盖 instructions/任务/工具子集/model | CAMEL `_create_new_agent`、OpenAI SDK `clone()` | 最小；AgentNode 扩展现有覆盖字段即可起步 |
| **档 2：Send 式 fan-out** | 同一 spec × N 份并行实例（map-reduce） | LangGraph Send API | 与动态规格正交；DAGScheduler 支持节点多实例 |
| **档 3：全内联规格 + CREATE_WORKER** | 规划器从零生成 spec（小 schema + 结构化输出 + 实例化前校验）；执行中途动态增节点 | CAMEL WorkerConf + RecoveryStrategy | 超出主流的差异化部分，安全边界自定义 |

### 11.3 档 3 的安全边界清单（无成熟先例，需自立规矩）

- 规格校验：工具 ⊆ 宿主池（正向投影强制）、model 引用有效（复用 subagents validate / ModelReasoningResolver）、id 唯一性。
- 能力只收紧不放宽：动态 spec 不得超越宿主能力；SecurityPolicyHook 无条件生效。
- 生命周期：临时定义随 DAG plan 落盘（plan artifact），不写 catalog；用户主动「转正」才进 `~/.insighta/subagents`。
- 状态隔离：每实例独立子会话；失败恢复策略集（RETRY/REPLAN/REASSIGN/DECOMPOSE/CREATE_WORKER）作为 Orchestrator 词汇表引入。

### 11.4 诚实声明

没有任何主流框架实现「规划器输出 DAG、每节点全新 spec」的完整闭环——这条路没有成熟的安全/质量先例可抄。先从档 1 起步风险收益比最好；档 3 的每个环节都需要自己定义并验证边界。

## 12. 查证方法与可信度说明

- 两路 researcher 并行（图/工作流类 + 团队/角色类），优先官方文档与 GitHub 源码；CAMEL 结论直接来自 master 分支 `workforce.py` 源码阅读。
- 文中明确区分「官方文档/源码证实」与「推断」：LangGraph 节点内现场构造、ADK orchestrator 内构造 LlmAgent、OpenAI SDK「LLM JSON → Agent(**spec)」均为推断（框架不禁止但无官方示例）；ADK YAML 配置方向未查证原文，不作为论断。
- 原始报告（含逐框架完整 API 代码）存于调研会话 artifact：父会话 `7ecfc2b8d387` 的 `delegate_batch_20261118_084625016_*`；子会话 `e621aee40994`（图/工作流路）与 `8884a62f9cfe`（团队/角色路）。
- 版本时点：2026-11-18。ADK 2.0 Dynamic Workflows、MS Agent Framework 均为活跃演进项目，引用 API 可能随版本变化。