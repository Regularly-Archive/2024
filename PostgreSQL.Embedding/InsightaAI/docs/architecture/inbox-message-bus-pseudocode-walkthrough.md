# Insighta Inbox 消息总线 · 伪代码推演（设计文档姊妹篇）

> 状态：**v1.1（2026-12-15；§1-9 核心机制推演随设计文档 v1.1 产出，§10 handoff 端到端推演同日补充）**。目的：用可执行的伪代码把 [inbox-message-bus-design.md](inbox-message-bus-design.md) v1.1 的核心机制推演一遍，验证 R3 评审（12 Major）的修订在时序上真的成立，并把「文本看着对、代码写着写崩」的缝隙提前暴露。**发现编号 W1/W2/W3、H1/H2/H3 均已落盘回主文档**，本篇是推演过程的完整留档，施工时按节对照。
>
> 伪代码为 C# 风格示意，省略错误处理样板；`AtomicMoveIfAbsent(src, dst)` = §3.7 定义的 no-overwrite 原子落位原语（源消失返回 false）。

## 1. 推演方法

按消息生命周期走全链：发布 → 扫描/认领 → 回收 → 终态化/确认 → stop 边界 → GC。每个环节把对应的主文档契约翻成代码，再用 R3 的时序反例（T01-T14）逐个注入验证。推演中暴露、主文档未说死的问题记 W 编号。

## 2. 发布方

```csharp
function SendEnvelope(target, envelope):
    # R3-m01: 两类失败分开
    if not SessionExists(target.kernelId):          # 接收方预检
        return SendBlocked("target_absent")         # 不落任何总线文件（§2.3）

    # R3-M02: 跨进程互斥的「复查 → 发布」临界区
    AcquirePublishMutex(envelope.id)                # W2: 原语见 §3.7「互斥原语」
    try:
        if ScanStateFamily(target, envelope.id):    # 全状态族：pending/claim-*/done/failed/dead
            return SendRejected("already_sent")
        tmp = WriteEnvelope(envelope,               # {id}.json.tmp-{writer}-{ts}，§3.7 tmp 词法
                            lexFamily="tmp")
        # 发布互斥协议（R3-M01）：单步 rename，无占位
        moved = AtomicMoveIfAbsent(tmp, target / "handoff" / f"{envelope.id}.json")
        if not moved:
            return RaceLost()                       # 目标名被占 = 他人已发布同 id → 按已发送处理
        return Delivered()
    finally:
        ReleasePublishMutex(envelope.id)
```

**推演结论**：通过。tmp 词法独立于状态族 → 扫描器永远看不到半成品；rename 落败即竞态裁决 → 无第二份 pending。R3-M01 的 T01（零字节 pending 从未可见）在该结构下结构性成立。

## 3. 扫描与认领

```csharp
function ScanPending(endpoint):                     # 新 Inbox 扫描器（R3-m07，三层）
    for typeDir in ListDirs(endpoint):              # 第 1 层：type
        if typeDir.StartsWith("_"): continue        # _archive/、_ 协调名族忽略（§9）
        for f in ListFiles(typeDir):                # 第 2 层：文件
            state = ParseStateLexeme(f)             # pending / claim-* / done / failed / dead / tmp-* 
            if state == Pending:
                yield (typeDir, f)

function Claim(endpoint, envelopeId, consumer):
    src = endpoint / "handoff" / f"{envelopeId}.json"
    dst = src + f".claim-{consumer}-{NowEpochMs()}"
    # R3-M04: 认领令牌 = {c}-{ts}；claim 间可区分（c 不同即互异，同毫秒无碰撞）
    moved = AtomicMoveIfAbsent(src, dst)
    if moved:  return ClaimHandle(token=f"{consumer}-{ts}", monoAnchor=NowMono(), leaseMinutes=10)
    else:      return RaceLost()                    # ENOENT = 已被别人拿走，不重试（§3.2）
```

**推演结论**：通过，但暴露 **W1**——`ClaimHandle` 同时携带 `monoAnchor`（单调锚点）与文件名 wall clock ts，两种时钟对应两条判定路径；若文档不指定唯一权威，本地持有者与回收方可能对同一 claim 得出不同的「是否过期」。已修订：**跨进程租期判定唯一权威 = 文件名内嵌 wall clock ts，单调锚点仅本地补偿**（§4.2 W1）。

## 4. 回收与复活竞态（R3-M04）

```csharp
function ReclaimStaleClaim(claimPath):              # 任一消费者可调用
    oldToken = ParseToken(claimPath)
    # R3-M04: 「可能重建 claim 名称的操作」必须与回收/删除共享互斥
    AcquireMutex(KeyFor(claimPath))                 # W2: id 键控互斥
    try:
        # 毒性测试：当前 claim 还是不是我看到的那一个
        if not ClaimExists(claimPath):              # 已被回收/终态化
            return RaceLost()
        env = ReadEnvelope(claimPath)
        if (env["_attempts"] ?? 0) >= 2:
            AtomicMoveIfAbsent(claimPath, ToFailed(claimPath))   # §4.4 执行类单步
        else:
            AtomicMoveIfAbsent(claimPath, ToPending(claimPath))  # M04 路径③：单步回滚，无改写中间态
    finally:
        ReleaseMutex(KeyFor(claimPath))
```

**推演结论**：通过。R3 复活时序（A 暂停 → 租期过期 B 回收重建 → A 恢复 rename 旧名）被互斥区 + 毒性测试堵死：A 恢复后在互斥区第一步就发现 claim 名不在，放弃。但推演中暴露 **W2 的本质**：M02（发布临界区）、M04（回收临界区）、M06（会话写权）三处各自说「须互斥」，若各自实现必然漂移——已落盘 §3.7「互斥原语」小节：**统一原语、键分两轴**（信封操作以 id 为键，会话写权以 kernelId 为键），形态候选锁文件族 vs 命名互斥，P0 拍板（倾向锁文件族：双端一致、GC 兜底残留）。

## 5. 终态化与确认点（R3-M05）

```csharp
function DesktopDeliver(claim, handle):
    spawn     = SpawnRun("--session", handle.kernelId)      # 唤醒 run
    _         = spawn.RunStartedObserved                    # 视图态: in-flight（不标 done！）
    injected  = BuildTaskFile(handle.batch)                 # R3-M12 投影契约（逐消息边界）
    messageId = agent.AppendMessageAsync(injected)          # ← R3-M05 确认点：持久化成功
    if messageId is not null:
        foreach env in handle.batch:
            Transition(env, Done, note={"_doneAt": NowUtc(), "_msgId": messageId})  # m06-② 起算点
    else:
        RollbackToPending(handle.batch)                     # 放弃 → pending，不耗 attempts
```

**推演结论**：通过。R3-M05 的 T05 时序（`run.started` 后杀进程）在此结构下不会产生 done——`AppendMessageAsync` 失败时 batch 整体回 pending。顺带确认 **W3**：批量确认的原子性（部分成员失败则整批不确认，禁止「半批 done」）是 M12「保留消息边界」在消费侧的必然推论，主文档未明说——已补 §4.2 契约④。

## 6. stop 边界（方案 A 装配，决策 #14）

```csharp
function StopPipelineOnAgentStopped(context):
    candidates = []
    foreach policy in Policies:                     # R3-M11: 评估仅生成候选
        candidates += policy.Evaluate(context)      # InboxStopPolicy 只扫描，不 claim 不 done
    if InboxSoftBudgetExhausted(candidates):        # 独立 Soft 档（T08：不与 todo 共享预算）
        return Allow(fallbackReasonHint=true)
    merged    = NormalizeAndMerge(candidates, 700)  # 逐策略截断 → 合并（§8.4b）
    injected  = BuildSystemInjection(merged)
    persisted = context.AppendInjectionAsync(injected)   # R3-M05 确认点
    if not persisted:
        return Allow()                              # 放弃消费（回滚 pending），不阻塞放行
    foreach env in candidates.Selected:             # T09：只有完整入选者才消费
        Claim(env); Transition(env, Done)           # 持久化成功后才消费提交（三阶段契约）
    return Allow()
```

**推演结论**：通过。方案 A 装配落点：`RunApplication` 默认 `Policies += InboxStopPolicy`；`ChatApplication` 按 ui-prefs per-session 开关（默认关）；内部子代理 P2-② 扩展点；外部子代理结构性排除。T08（独立预算）/ T09（未入选不确认）均成立。

## 7. GC（§9）

```csharp
function GarbageCollect():
    # W2: 逐 id 取互斥，不锁目录
    foreach claim in ScanClaims():
        AcquireMutex(IdOf(claim))
        try:
            if TerminalSiblingExists(claim):        # M4 前置检查：同 id 终态已存在
                DeleteFile(claim)                   # 只删 claim，不回收 pending
            elif WallClockAge(claim.ts) > 10min:    # W1: 权威 = 文件名 wall clock ts
                ReclaimStaleClaim(claim)            # §4 复活竞态路径复用（互斥 + 毒性测试）
        finally: ReleaseMutex(IdOf(claim))
    foreach tmp   in ScanTmp():   if Age(tmp) > 1d:  Delete(tmp)        # tmp 清扫
    foreach done  in ScanDone():  if DoneAt(done) > 7d: Delete(done)    # W3: 起算 = _doneAt 注记
    foreach dead  in ScanDead():  if Age(dead) > 30d: Archive(dead)     # m08: tmp 名先落 _archive/，最终名 rename
    # m08 删除边界自然满足：Delete(源) 仅在归档副本成功落位后发生
```

**推演结论**：通过。

## 8. 覆盖矩阵（R3 Major ↔ 推演节）

| R3 条目 | 推演节 | 结论 |
|---|---|---|
| M01 发布互斥 / T01 | §2 | 结构性成立 |
| M02 幂等互斥 / T02 | §2 | 成立（依赖 W2 原语） |
| M04 认领令牌与复活竞态 / T03 | §4 | 成立（依赖 W2 原语） |
| M05 确认点 / T05 | §5 | 成立（衍生 W3 批量原子性） |
| M06 会话独占 / T06 | §2/§4（kernelId 轴） | 成立（依赖 W2 原语） |
| M07 同一裁决 / T07 | §6（裁决源注入） | 成立 |
| M10 mounted / T10 | 不在推演范围（desktop 侧，待 desktop 施工对照） | — |
| M11 三阶段契约 / T08-T09 | §6 | 成立 |
| M12 投影契约 / T14 | §5 | 成立 |

未覆盖项：M03（身份三绑定——纯校验逻辑，无时序可推）、M08/M09（裁决来源与 IM 审批——策略层，P2-③ 对照）、M10（desktop 判据——desktop 施工时推演）。

## 9. W 发现处置记录

| # | 发现 | 主文档落盘位置 | 状态 |
|---|---|---|---|
| W1 | 租期判定唯一权威 = wall clock ts，单调锚点仅本地补偿 | §4.2 时钟源纪律 | ✅ 已落盘 |
| W2 | 统一互斥原语（id 键 / kernelId 键两轴），锁文件族 vs 命名互斥待 P0 拍板 | §3.7 互斥原语小节 | ✅ 已落盘（形态待 P0） |
| W3 | 批量投递原子确认（禁止半批 done） | §4.2 契约④ | ✅ 已落盘 |

## 10. handoff 端到端推演（P2-①：会话 A → 会话 B，2026-12-15 补充）

P2-① 首发场景的全链路推演。关键前提：**handoff 默认 delivery=passive**（§6.2 矩阵「会话间移交，人可见即可」，哲学门保守侧；决策 #5 发送端确认双保险），wake 是发送端显式选择。

### 10.1 发送侧（session_send 工具，决策 #3/#5）

```csharp
function SendHandoff(fromSession /*A*/, toSession /*B*/, payload, delivery = Passive):
    # —— 发送前预检（§3.7-4：一切发生在 tmp 写出之前）——
    if fromSession.kernelId == toSession.kernelId:
        return UIError("自投递拒绝")              # B-M7；直写盘的绕过由投递侧裁决拦截（§5.2）
    if not SessionExists(toSession.kernelId):
        return UIError("目标会话不存在")          # R3-m01：发送准备失败，不落任何文件（§2.3）
    if OverLimit(payload):                        # 8KB body / 64KB 信封 / B 积压 ≥32 预检
        return UIError("超限，改走 refs 指针")
    # —— 幂等临界区（§2 同构，W2 原语 id 键控）——
    AcquireMutex(IdKey(newId))
    try:
        if ScanStateFamily(toSession, newId): return RaceLost()
        tmp = WriteEnvelope({ id: newId, type: "handoff",
                              from: {kind:"session", id: A.kernelId},
                              to:   {endpoint: B.kernelId},
                              delivery, inbound: Allow,
                              contextId: payload.contextId ?? NewUlid(),
                              replyTo:  payload.replyTo  ?? null })
        AtomicMoveIfAbsent(tmp, Inbox/B/"handoff"/f"{newId}.json")   # M01 单步发布
    finally: ReleaseMutex(IdKey(newId))
    # pending 已落盘；desktop watcher 3s 防抖 → DispatchOnArrival（§8.2）
```

### 10.2 到达侧（desktop 传话员，§8.2 八步）

```csharp
function DispatchOnArrival(B):                       # watcher 3s 防抖 → 全根扫描
    for env in ScanPending(B):
        if !SessionExists(B):        Transition(env, Failed("target_absent"));   continue   # 步2
        if env.to.endpoint != B:     Transition(env, Failed("target_mismatch")); continue   # 步3（M03 三绑定）
        switch (TriState(B)):                                                                     # 步4 §8.1
        case Cold:         FireUI("inbox_received", env);  continue     # 只点亮，绝不 spawn（冷启动安全门）
        case Running/AwaitingInput: continue                           # 等 stop 边界（§8.4b）或空闲钩子
        case Mounted:
            verdict = Adjudicate(env)                                               # 步5 §6.1
            if verdict == Refuse:  Transition(env, Failed("refused")); continue
            if verdict == AskWake: HoldAsClaim(env);  continue                     # B-M6 独占待批态
            if env.delivery == Wake: WakeAndConfirm(B, [env])                      # 步6-8
            else:                    FireUI("inbox_received", env)                 # passive：点亮，留 pending
```

### 10.3 六条时序走查

| # | 场景 | 路径 | 结果 |
|---|---|---|---|
| S1 | B **cold**（从未打开） | 步4 点亮跳过 | pending 躺着，无 spawn；人打开 B → cold→mounted → 重新裁决 |
| S2 | B **mounted+idle**，默认 passive | 步5 passive×allow → 点亮不唤醒 | 人 resume B 时消费（desktop 空闲钩子 spawn 或 CLI §8.4 turn 边界，§7.2 claim 竞争裁决，无歧义） |
| S3 | B **mounted+idle**，显式 `wake` | 步6-8 全程 | spawn → **输入持久化成功才 done**（M05/W3 批原子）；run.started 仅 in-flight |
| S4 | B **running**（desktop spawn 活着） | 步4 跳过 | 三个接盘者：空闲钩子（run 退出 then 重扫）、stop 边界（§8.4b）、M06 kernelId 互斥串行化 |
| S5 | B 由 **CLI 常驻**（方案 A 开关开） | desktop 唤醒撞 M06 会话互斥 | 与 CLI stop 边界竞争 → 至多一个历史写入进程（T06）；落败方消息照常可见 |
| S6 | B 不存在 / 投递中被删 | 预检直接报错（无文件）/ 步2 → `failed(target_deleted)` | T12，无 pending 被静默归档 |

### 10.4 回信与防环（B → A）

```csharp
function OnFinishTask(origMsg):                      // B 的 run 内
    reply = BuildEnvelope(type: "handoff",
        from: {session, B.kernelId}, to: A.kernelId,
        contextId: origMsg.contextId,                // 沿用链 id（防环计数键）
        replyTo:   origMsg.id)                       // #3：声明回信地址
    SendEnvelope(A, reply)                           // 同一临界区；A 侧到达后走相同八步
    // §8.7 防环：A↔B 每次自动唤醒 contextId 计数 +1；10 分钟 ≥6 次且无真人介入
    // → inbox_paused，人工恢复。真人信号排除自动唤醒输入（M12，防计数被重置）
```

T14 在 `ProjectMessages(batch)`：A、C 来源不同的 handoff 合并投递给 B，投影逐消息保留 id/contextId/replyTo，B 的回信各回各链。

### 10.5 H 发现处置记录

| # | 发现 | 性质 | 处置 |
|---|---|---|---|
| H1 | §8.2 流水线第 8 步仍是「run.started → done」——M05 落盘时的同步遗漏 | 真缺陷（文本自相矛盾） | ✅ 已修（主文档 §8.2 步8 = 输入持久化成功 → done + W3 批原子） |
| H2 | 内部子代理可发 handoff 到任意会话（`from.kind="session"` 是声明不是凭证，#13 同构面） | 信任模型边界，非缺陷（威胁模型：不可信的是外部 im，本机内核写出的一切同属可信域） | ✅ 已落盘（主文档 §5.2 信任锚边界） |
| H3 | passive handoff 在 desktop 长期不在场时无人点亮 | 设计内行为（CLI resume 的 turn/stop 边界照常消费；cold 等人是哲学门本意；积压 32 兜底） | 无需改动 |
