# Insighta Inbox 消息总线 · 伪代码推演（设计文档姊妹篇）

> 状态：**v1.1（2026-12-15；§1-9 核心机制推演随设计文档 v1.1 产出，§10 handoff 端到端推演同日补充）**。目的：用可执行的伪代码把 [inbox-message-bus-design.md](inbox-message-bus-design.md) v1.1 的核心机制推演一遍，验证 R3 评审（12 Major）的修订在时序上真的成立，并把「文本看着对、代码写着写崩」的缝隙提前暴露。**发现编号 W1/W2/W3、H1/H2/H3 均已落盘回主文档**，本篇是推演过程的完整留档，施工时按节对照。——W2 已拍板采纳（2026-12-15，实验 20/20，报告见 D:/test/w2-lock-experiment/EXPERIMENT-REPORT.md）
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
        # R4-M07: 全局幂等落实为全局查找——全局 id 索引（GC 随终态清理）或全域查询；
        # 仅查 target 目录局部是语义漂移（同 id 跨 endpoint 顺序重发会双发）
        if GlobalIdIndex.HasPublishRecord(envelope.id):
            return SendResult("target_exists")      # 查实发布记录，返回已发送事实
        tmp = WriteEnvelope(envelope,               # {id}.json.tmp-{writer}-{ts}，§3.7 tmp 词法
                            lexFamily="tmp")
        # 发布互斥协议（R3-M01）：单步 rename，无占位
        moved = AtomicMoveIfAbsent(tmp, target / "handoff" / f"{envelope.id}.json")
        if not moved:
            # R4-M07: false 有两种原因，必须分流——
            if TargetPendingExists(target, envelope.id):
                return SendResult("target_exists")  # 目标名被占 = 他人已发布同 id → 已发送
            return SendResult("source_vanished")    # tmp 消失且无发布记录 → 发送失败，不谎报已发送
        GlobalIdIndex.Record(envelope)              # 可恢复的全局 id 索引
        return SendResult("published")
    finally:
        ReleasePublishMutex(envelope.id)
```

**推演结论**：通过。tmp 词法独立于状态族 → 扫描器永远看不到半成品；rename 落败按目标存在性分流（R4-M07：`source_vanished` 不得谎报已发送）→ 无第二份 pending。R3-M01 的 T01（零字节 pending 从未可见）在该结构下结构性成立。T02b（同 id 跨 endpoint/type、顺序与并发两形态）依赖全局 id 索引的实现完整性。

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
    ts = NowEpochMs()                               # W1: 只采样一次
    epoch = NewUlid()                               # R4-M05: 每次认领新生成唯一代次
    dst = src + f".claim-{consumer}-{ts}-{epoch}"
    # R3-M04 → R4-M05: 认领令牌 = {c}-{ts}-{epoch}；ts 只计龄，代次保证唯一——
    # 同毫秒归还再认领、时钟前跳后校回旧值，{c}-{ts} 都会重复，epoch 消除之
    moved = AtomicMoveIfAbsent(src, dst)
    if moved:  return ClaimHandle(token=f"{consumer}-{ts}-{epoch}", monoAnchor=NowMono(), leaseMinutes=10)
    else:      return RaceLost()                    # ENOENT = 已被别人拿走，不重试（§3.2）
```

**推演结论**：通过，但暴露 **W1**——`ClaimHandle` 同时携带 `monoAnchor`（单调锚点）与文件名 wall clock ts，两种时钟对应两条判定路径；若文档不指定唯一权威，本地持有者与回收方可能对同一 claim 得出不同的「是否过期」。已修订：**跨进程租期判定唯一权威 = 文件名内嵌 wall clock ts，单调锚点仅本地补偿**（§4.2 W1）。**R4-M05 补强**：所有比较认领令牌的场合（Held 回调、回滚、确认、done 改写）必须比较**完整代次**，不得只检查同名路径存在。

## 4. 回收与复活竞态（R3-M04；R4-M04/M05/M06 修订）

```csharp
# R4-M04 纪律⑥: 原语不可重入——拆「负责取锁的入口」与「已持锁的回收操作」。
# 旧版 ReclaimStaleClaim 内部取锁、GC 持锁后调用会死等自己（R4 指正的伪代码 bug）。
function ReclaimStaleClaim(envelopeId, seenToken):   # 入口：负责取锁（任一消费者可调用）
    AcquireMutex(IdKey(envelopeId))                  # W2/R4-M04: id 键控互斥（OS 级句柄锁，P0 定形）
    try:
        return ReclaimStaleClaimLocked(envelopeId, seenToken)
    finally:
        ReleaseMutex(IdKey(envelopeId))

function ReclaimStaleClaimLocked(envelopeId, seenToken):   # 已持锁操作：GC 直接调用
    # 毒性测试 1（R4-M05 升级）：完整代次比较，不是同名路径存在性——
    cur = CurrentClaimName(envelopeId)               # 扫描状态族取当前 claim 全名
    if cur is null or TokenOf(cur) != seenToken:     # 含 {c}-{ts}-{epoch} 整体比较
        return RaceLost()                            # 已被回收/重建/终态化
    env = ReadEnvelope(cur)
    # 毒性测试 2（R4-M06）：回收前先查批次接收记录对账——
    if BatchReceipts.ContainAny(env.batchId):        # 批已持久化（接收记录=逻辑提交点）
        Transition(cur, Done, note={"_reconciled": true})   # 只补终态投影，绝不回 pending
        return Reconciled()
    # 毒性测试 3（R4-M05）：时间异常保留并告警——
    if WallClockAnomaly(cur.ts):                     # 回拨/前跳疑似（与本地锚点矛盾）
        Log.Warning("claim lease check anomaly, kept"); return Kept()
    if WallClockAge(cur.ts) <= 10min:                # 未到期
        return Kept()
    if (env["_attempts"] ?? 0) >= 2:
        AtomicMoveIfAbsent(cur, ToFailed(cur))       # §4.4 执行类单步
    else:
        AtomicMoveIfAbsent(cur, ToPending(cur))      # M04 路径③：单步回滚，无改写中间态
    return Reclaimed()
```

**推演结论**：通过。R3 复活时序（A 暂停 → 租期过期 B 回收重建 → A 恢复 rename 旧名）被互斥区 + 完整代次毒性测试堵死：A 恢复后在互斥区第一步发现当前代次 ≠ 自己的令牌，放弃——旧版只查「同名路径存在」不比较代次（R4-M05 指正），时钟异常场景会误判。**W2 的本质与终局**：M02（发布临界区）、M04（回收临界区）、M06（会话写权）三处须统一互斥原语、键分两轴——**原倾向「锁文件族（存在性互斥 + 超龄 GC）」已被 R4-M04 实测否决**（Windows NTFS + Node 22.19.0 探测：holder 后缀变体 6 进程全成功击穿互斥；句柄开着路径仍可易主），P0 选型改为**固定协调文件 + OS 级句柄/字节区间锁**（.NET `LockFileEx`/`FileShare.None` ↔ Node 打开互斥已实测有效；**跨运行时崩溃恢复语义未验证，P0 实验项，未拍板不施工**）。另两处持有纪律（R4-M04）：跨轴顺序 kernelId 在前、id 按规范序在后；**不得持有 id 锁等待审批/子进程/kernelId 写权**。

## 5. 终态化与确认点（R3-M05；R4-M06 修订）

```csharp
function DesktopDeliver(claim, handle):
    spawn     = SpawnRun("--session", handle.kernelId)      # 唤醒 run
    _         = spawn.RunStartedObserved                    # 视图态: in-flight（不标 done！）
    injected  = BuildTaskFile(handle.batch)                 # R3-M12 投影契约（逐消息边界）
    # R4-M06: 批次接收记录 = 逻辑提交点（一批一个提交事实），done 文件只是可恢复投影——
    receipt   = WriteBatchReceipt(handle.batchId,           # batchId/成员信封 id/目标/预分配 Message.Id
                                  members=handle.batch, target=handle.kernelId)
    messageId = agent.AppendMessageAsync(injected)          # ← R3-M05 确认点：持久化成功
    if messageId is not null:
        MarkBatchReceived(handle.batchId)                   # 提交事实先行落盘（崩溃恢复依据）
        foreach env in handle.batch:
            Transition(env, Done, note={"_doneAt": NowUtc(), "_msgId": messageId})  # 投影补齐
    elif DeliveredProvable(handle.batchId):                 # 确证未接收（接收记录不存在且历史无成员）
        RollbackToPending(handle.batch)                     # → pending，不耗 attempts
    else:
        HoldForReconciliation(handle.batch)                 # R4-M06: 结果未知 → 保持 claim 转待对账，
        # 不重投、不转 failed——SessionManager 先追加后更新索引（SessionManager.cs:34-38）证明
        # 「调用失败 ≠ 未接收」；恢复时按接收记录对账（已接收补 done / 未接收回滚 / 未知保持）
```

**推演结论**：通过。R3-M05 的 T05 时序（`run.started` 后杀进程）在此结构下不会产生 done。R4-M06 修掉旧版的第三分支缺陷：`AppendMessageAsync` 失败直接整批回 pending 会把「结果未知」（已写入 JSONL 但索引更新失败/回执丢失）误判为未接收，重复投递已持久化的消息；A.done 后崩溃 B 仍 claim 的窗口由接收记录对账覆盖（GC/租约回收同序，见 §4 毒性测试 2）。W3 批量原子性（禁止「半批 done」）是 M12「保留消息边界」在消费侧的必然推论，主文档 §4.2 契约④⑤已完整定义。

## 6. stop 边界（方案 A 装配，决策 #14；R4-M03 四阶段重写）

```csharp
function StopPipelineOnAgentStopped(context):
    # 阶段一：评估仅生成候选（R3-M11）——InboxStopPolicy 只扫描，不 claim 不 done 不注入
    candidates = []
    foreach policy in Policies:
        candidates += policy.Evaluate(context)
    # 阶段二：预算过滤（R4-M03：发生在认领之前——被过滤消息不留任何已写投影，截断后的
    # 确认不保证 T09，半段文本同样不得进模型上下文）
    selected  = BudgetFilter(candidates)            # Inbox 独立 Soft 档，不与 todo 共享（R4-M03：互不短路）
    # 阶段三：认领取得处置权（R4-M03：认领先于任何历史写入——desktop 抢先 claim 后
    # chat 不得再写该消息；仅成功认领的成员进入投影）
    claimed   = []
    foreach env in selected:
        h = Claim(env, consumer="cli")
        if h is ClaimHandle and Adjudicate(env) passes:   # 复核准入
            claimed += (env, h)
    if claimed is empty and NoOtherPolicyWantsContinue:
        return Allow()                              # 无可执行候选才按其余策略决定停止
    injected  = BuildSystemInjection(claimed, 700)  # 仅成功认领成员；逐策略截断→合并
    # 阶段四：AgentLoop 唯一追加一次 → 持久化成功 → done → 继续下一轮
    persisted = context.AppendInjectionAsync(injected)    # 唯一写入点（R4-M03：禁止多处追加）
    if not persisted:
        Rollback(claimed); return Allow()           # 放弃消费，不阻塞放行
    foreach (env, h) in claimed:
        Transition(env, Done)                       # 持久化成功后确认（四阶段：确认）
    return ContinueNextRound()                      # ← R4-M03 核心：不是 Allow！注入后的
    # 模型调用让 followup 获得继续执行的机会；Allow = 允许停止（AgentLoop.cs:308-315），
    # 旧版 done 后 return Allow() 使消息被消费却无下一轮，语义漂移被 R4 抓出
```

**推演结论**：通过（R4-M03 修复后）。方案 A 装配落点：`RunApplication` 默认 `Policies += InboxStopPolicy`；`ChatApplication` 按 #14 per-session 开关（默认关，R4-m01：与 #8 开关分立、初建与 /model 重建均重读）；内部子代理 P2-② 扩展点（父模板复制显式清除 Inbox 能力，R4-M01）；外部子代理结构性排除。**独立预算判据（R4-M03）**：Todo 已轻推、Inbox 未用时 Inbox 仍可消费一次；Inbox 预算耗尽时 Inbox 退出自身裁决，不改变 Todo Hard 拒绝的原判——现状代码是管线级共享计数（`_nudgeCount`），改造为按策略分账属 P2-② 范围，验收 T08 按「互不短路」语义断言。T09（未入选不确认、无半段文本进模型）在阶段二前置过滤下成立。

## 7. GC（§9）

```csharp
function GarbageCollect():
    # W2/R4-M04: 逐 id 取互斥，不锁目录；跨轴顺序 kernelId 在前、id 按规范序
    foreach claim in ScanClaims():
        AcquireMutex(IdKey(IdOf(claim)))
        try:
            if TerminalSiblingExists(claim):        # M4 前置检查：同 id 终态已存在
                DeleteFile(claim)                   # 只删 claim，不回收 pending
            elif WallClockAge(TokenOf(claim).ts) > 10min:   # W1: 权威 = 文件名 wall clock ts
                # R4-M04/M06: 直接调用已持锁版（入口版会重入死等自己）；内部先对账接收记录
                ReclaimStaleClaimLocked(IdOf(claim), TokenOf(claim))
        finally: ReleaseMutex(IdKey(IdOf(claim)))
    foreach tmp   in ScanTmp():   if Age(tmp) > 1d:  Delete(tmp)        # tmp 清扫
    foreach done  in ScanDone():  if DoneAt(done) > 7d: Delete(done)    # W3: 起算 = _doneAt 注记
    foreach dead  in ScanDead():  if Age(dead) > 30d: Archive(dead)     # m08: tmp 名先落 _archive/，最终名 rename
    # R4-M09: 孤儿目录归档改逐文件——锁内复核原件仍为终态才归档；全部归档后仅尝试
    # 非递归删除空目录（目录非空 = 有新成员，保留退出）；整目录归档会吞迟到发布的 pending
```

**推演结论**：通过（R4-M04 重入修复 + M09 逐文件归档后）。原版在持有 `IdKey(IdOf(claim))` 的 try 内调用 `ReclaimStaleClaim`（其内部再取同一把锁）——不可重入原语下死等自己，是 R4 抓出的第二个伪代码 bug；拆分后 GC 与其他消费者的回收路径共享同一「已持锁操作」，毒性测试（代次比较 + 接收记录对账 + 时间异常保留）在两路完全一致。

## 8. 覆盖矩阵（R3 Major ↔ 推演节；R4 复核后）

| R3 条目 | 推演节 | 结论 |
|---|---|---|
| M01 发布互斥 / T01 | §2 | 结构性成立 |
| M02 幂等互斥 / T02(T02b) | §2 | 成立（R4-M07 全局 id 索引实现后；仅局部查找不成立） |
| M04 认领令牌与复活竞态 / T03 | §4 | 成立（R4-M05 代次毒性测试后） |
| M05 确认点 / T05 | §5 | 成立（R4-M06 接收记录对账后三分支闭环） |
| M06 会话独占 / T06 | §2/§4（kernelId 轴） | 成立（依赖 W2/R4-M04 OS 句柄锁 P0 定形） |
| M07 同一裁决 / T07 | §6（裁决源注入） | 成立（R4-M03 四阶段后） |
| M10 mounted / T10 | 不在推演范围（desktop 侧，待 desktop 施工对照；R4-m04 判据已修正） | — |
| M11 三阶段契约 / T08-T09 | §6 | 成立（R4-M03 升级四阶段；T08 按互不短路语义断言） |
| M12 投影契约 / T14 | §5 + §10.4 | 成立 |
| R4-M03 stop 顺序 | §6 | 修复（认领前置 + ContinueNextRound） |
| R4-M04 重入死锁 | §7 | 修复（入口/已持锁拆分） |
| R4-M06 崩溃恢复 | §5/§7 | 修复（接收记录对账三分支） |
| R4-M07 全局幂等 | §2/§10.1 | 修复（全局索引 + 四态分流） |
| R4-M08 verdict 绕过 | §10.2 | 修复（唯一有效动作） |

未覆盖项：M03（身份三绑定——纯校验逻辑，无时序可推）、M08/M09（裁决来源与 IM 审批——策略层，P2-③ 对照）、M10（desktop 判据——desktop 施工时推演）。

**推演口径（R4-N02）**：本矩阵仅声明「已展示时序」的成立；「仅有契约」的项（T06 的 kernelId 写权获取、T07 的策略源解析、T14 的完整回信映射）与「待故障验证」的项（W2 崩溃恢复四类故障、T05 扩展故障注入）不因本篇推演而视为已证明。

## 9. W 发现处置记录

| # | 发现 | 主文档落盘位置 | 状态 |
|---|---|---|---|
| W1 | 租期判定唯一权威 = wall clock ts，单调锚点仅本地补偿 | §4.2 时钟源纪律 | ✅ 已落盘；R4-M05 补代次后仍成立（年龄只触发复核） |
| W2 | 统一互斥原语（id 键 / kernelId 键两轴） | §3.7 互斥原语小节 | ✅ 契约已落盘；**形态已被 R4-M04 实测重写**——锁文件族否决，OS 级句柄锁为首选验证，跨运行时崩溃恢复待 P0 实验，未拍板不施工 |
| W3 | 批量投递原子确认（禁止半批 done） | §4.2 契约④ | ✅ 已落盘；R4-M06 补契约⑤（接收记录=逻辑提交点 + 恢复对账） |

R4 复核的 16 项（M01-M10/m01-m04/N01-N02）处置记录见主文档 §12；本篇 §2-§7 的伪代码已按其全部修订同步重写，§10 的 handoff 推演同步修复（verdict 唯一动作源、busy 独立处置、S1-S6 边界）。

## 10. handoff 端到端推演（P2-①：会话 A → 会话 B；R4-M02/M08/M09/M10/m03 同步修订）

P2-① 首发场景的全链路推演。关键前提：**handoff 默认 delivery=passive**（§6.2 矩阵「会话间移交，人可见即可」，哲学门保守侧；决策 #5 发送端确认双保险），wake 是发送端显式选择。**分期差异（R4-M08）**：P2-① 环境没有 Inbox stop（P2-② 才装配），有效 wake 也必须能靠 desktop 空闲钩子/退出重扫处置；passive 留给下一次合法读取——两期验收分开。

### 10.1 发送侧（session_send 工具，决策 #3/#5）

```csharp
function SendHandoff(fromSession /*A*/, toSession /*B*/, payload, delivery = Passive):
    # —— 发前确认前置（决策 #2 Held 默认开；R4-M10/M08）——
    # 确认发生在临界区之外：不得持有 id 锁等待人工操作；拒绝或无应答不得以默认放行为由发布
    if not ConfirmBeforeSend(toSession, payload, delivery):
        return UIError("send_cancelled")
    # —— 发送前预检（§3.7-6：一切发生在 tmp 写出之前）——
    if fromSession.kernelId == toSession.kernelId:
        return UIError("自投递拒绝")              # B-M7；直写盘的绕过由投递侧裁决拦截（§5.2）
    if not SessionExists(toSession.kernelId):
        return UIError("目标会话不存在")          # R3-m01：发送准备失败，不落任何文件（§2.3）
    if OverLimit(payload):                        # 8KB body / 64KB 信封 / B 积压 ≥32 预检
        return UIError("超限，改走 refs 指针")
    # —— 幂等临界区（§2 同构，W2/R4-M04 原语 id 键控；不得在此等待人工操作）——
    AcquireMutex(IdKey(newId))
    try:
        if GlobalIdIndex.HasPublishRecord(newId):     # R4-M07：全局查找，非目标局部
            return SendResult("target_exists")
        tmp = WriteEnvelope({ id: newId, type: "handoff",
                              from: {kind:"session", id: A.kernelId},
                              to:   {endpoint: B.kernelId},
                              delivery, inbound: Allow,
                              contextId: payload.contextId ?? NewUlid(),
                              replyTo:  payload.replyTo  ?? null })
        # R4-M09: 发布提交前在临界区内复核目标仍可寻址——预检通过后暂停、删除在
        # 等待期完成的交错在此被拦截（结果 = 明确拒发，非静默成功）
        if not SessionExists(toSession.kernelId):
            return SendResult("target_deleted")       # 明确拒发；GC 逐文件归档不吞本条
        moved = AtomicMoveIfAbsent(tmp, Inbox/B/"handoff"/f"{newId}.json")   # M01 单步发布
        if not moved:
            return SendResult(TargetPendingExists(B, newId) ? "target_exists" : "source_vanished")
        GlobalIdIndex.Record(newId)
        return SendResult("published")
    finally: ReleaseMutex(IdKey(newId))
    # pending 已落盘；desktop watcher 3s 防抖 → DispatchOnArrival（§8.2）
    # R4-M10: 发送方是无回程的内部子会话时（#14 无排空点、不可 resume、desktop 恒 cold），
    # 信封标注「发送方无回程」——投递后只通知人；回信可达性由收件资格判定，不检查记录存在了事
```

### 10.2 到达侧（desktop 传话员，§8.2 八步；R4-M08 裁决唯一动作源）

```csharp
function DispatchOnArrival(B):                       # watcher 3s 防抖 → 全根扫描
    for env in ScanPending(B):
        if !SessionExists(B):        Transition(env, Failed("target_absent"));   continue   # 步2（仅观测到目标不存在；
                                                                                  # target_deleted 留给删除联动，双码分离 R4-M09）
        if env.to.endpoint != B:     Transition(env, Failed("target_mismatch")); continue   # 步3（M03 三绑定）
        switch (ClassifyKernelSession(B)):                                                  # 步4（R4-m04：先判本进程
        case Cold:         FireUIBadge("inbox_received", env);  continue   # 只点亮 badge（不展示内容），绝不 spawn；
        case Running/AwaitingInput: continue                           # 等 stop 边界（§8.4b）或空闲钩子重扫
        case Mounted:
            # 步5（R4-M08）：裁决产出唯一有效动作——原始 delivery 字段不参与任何分支判断，
            # 被凭证校验降级为 passive 的消息不因原始 wake 意图启动（旧版在此读 env.delivery，已修）
            verdict = Adjudicate(env)                  # ∈ {refused, unread, held, allow-wake}
            match verdict:
            case Refuse:    Transition(env, Failed("refused")); continue    # 不点亮不展示（D §5.2/§6.2）
            case Unread:    FireUIBadge("inbox_received", env); continue    # 点亮，留 pending
            case Held:      HoldAsClaim(env); continue                      # B-M6 独占待批态；
                            # 人工批准后重走裁决（批准 ≠ 自动启动）——最终获准集合非空才 spawn，
                            # 集合为空（如已降级 passive）只补 done/unread 投影
            case AllowWake: # 步6-8：仅最终获准唤醒的集合 claim → spawn → 输入持久化成功 → done
                h = Claim(env, consumer="desktop")
                ok = WakeAndConfirm(B, h)              # §8.3 组装 spawn；AppendMessage 失败 ≠ 未接收（§4.2 ⑤）
                if not ok and WriteLockBusy(B):        # R4-M02：busy 是独立结果，不是投递失败——
                    ReleaseClaim(h); KeepUnread(env)   # claim 立即归还、保留未读、不计失败/唤醒次数；
                    ScheduleRecheck(B)                 # desktop 按 kernelId 合并回滚事件限频重查，
                    continue                           # 写权释放后重新裁决（S5b：chat 退出后无新文件事件也兜底）
```

### 10.3 六条时序走查（R4 修订后）

| # | 场景 | 路径 | 结果 |
|---|---|---|---|
| S1 | B **cold** | 步4 点亮 badge 跳过 | pending 躺着，无 spawn；人打开 B → cold→mounted → 重新裁决。**边界例（R4-M08）**：已预注册但真人未激活 = cold（T10 断言分类为 cold，不是三态之外）；已知 refuse 的信封不点亮不展示 |
| S2 | B **mounted+idle**，passive（默认） | 步5 verdict=unread → 点亮不唤醒 | 「在已有回合内读取」与「触发新回合」是两个动作（R4-M08 S4）——退出钩子扫到非空 pending 但集合全为 passive 时**不得单独启动**；人 resume B 时消费（desktop 空闲钩子或 CLI stop 边界，§7.2 claim 竞争裁决） |
| S3 | B **mounted+idle**，显式 `wake` | 步6-8 全程 | **四个前提同时成立**（R4-M08：翻转任一即无越权启动）：#8 开关开、来源与准入有效（凭证降级不越回 wake）、防环未暂停、写权可得（busy 走归还重查）。spawn → 输入持久化成功才 done（M05/W3）；run.started 仅 in-flight |
| S4 | B **running** | 步4 跳过 | **两个接盘者**（R4-M02/M08 澄清：M06 互斥只串行化写方，不是接盘者）：空闲钩子（run 退出 then 重扫+重走裁决）、stop 边界（§8.4b，P2-② 装配后）。分期：P2-① 无 Inbox stop 也必须能靠退出重扫处置有效 wake；末次扫描后到达的消息由 watcher 下轮事件或限频重查兜底 |
| S5 | B 由 **CLI 常驻**（#14 开）且等待键盘输入 | desktop 唤醒撞 M06 会话写权 | **busy 独立处置（R4-M02）**：claim 立即归还、保留未读、不计失败与唤醒次数、限频重查——立即回滚重扫会让 watcher 反复 spawn 同一会话，按失败处理会让消息两次进 failed；chat 等输入期间无 stop 消费机会，退出后无新文件事件由重查兜底（S5b）；活跃回合的 stop 边界照常消费（S5a 分测） |
| S6 | B 不存在 / 投递中被删 | 预检直接报错（无文件）/ 步2 `failed(target_absent)`；删除联动清扫 → `failed(target_deleted)` | **双码分离（R4-M09）**：target_deleted = 明确命中删除联动；target_absent = 仅观测到目标不存在；GC 逐文件归档 + 临界区内复核，迟到发布不被整目录归档吞掉（T12） |

### 10.4 回信与防环（B → A；R4-m03/M10 修订）

```csharp
function OnFinishTask(origMsg):                      // B 的 run 内
    // R4-M10: 回信目的地逐条从原信封解析——replyTo 引用原消息 id、收件人取原 from；
    // 禁止批次级固定回信地址（A、C 合并投递给 B 时各回各链，T14 含无回程子会话来源）
    dest = ResolveReplyDestination(origMsg)           // = origMsg.from
    if not ConsumableMainSession(dest):              // R4-M10: 收件资格 = 可被消费的主会话
        FireUI("reply_unreachable", origMsg)         // 无可达回程：只通知人，或宿主发送时
        return                                       // 明确指定的授权父会话（显式授权，非推断）
    reply = BuildEnvelope(type: "handoff",
        from: {session, B.kernelId}, to: dest,
        contextId: origMsg.contextId,                // 沿用链 id（防环计数键）
        replyTo:   origMsg.id)                       // #3：声明回信地址
    SendEnvelope(dest, reply)                        // 同一临界区；A 侧到达后走相同八步
    // R4-m03: 完成通知是一次性终结消息——其本身不触发自动回执/自动唤醒，A→B→A 互答
    // 只在确有新任务时发生（续聊消息显式表达新请求）；终结回执到达即止，无新任务返回一次即止
    // §8.7 防环（R4-m03 口径）：仅成功启动的 run 对每条关联链至多 +1（busy/未读/拒绝/失败不计）；
    // 10 分钟 ≥6 次且无真人介入 → inbox_paused。真人介入清该链计数；人工恢复清被暂停维度计数，作用域分立
```

T14 在 `ProjectMessages(batch)`：A、C 来源不同的 handoff 合并投递给 B，投影逐消息保留 id/contextId/replyTo，B 的回信各回各链；第三个来源为无回程子会话时回信路径走 `reply_unreachable`，不串址。

### 10.5 H 发现处置记录

| # | 发现 | 性质 | 处置 |
|---|---|---|---|
| H1 | §8.2 流水线第 8 步曾是「run.started → done」——M05 落盘时的同步遗漏 | 真缺陷（文本自相矛盾） | ✅ 已修并经 R4 升级（§8.2 步8 = 输入持久化成功 → done；**AppendMessage 失败 ≠ 未接收**，未知转对账） |
| H2 | 内部子代理可发 handoff 到任意会话（`from.kind="session"` 是声明不是凭证） | 信任模型边界，非缺陷 | ✅ 已落盘（主文档 §5.2 信任锚边界）；R4-M10 补回信可达性——可信 ≠ 可达，收件资格另判 |
| H3 | passive handoff 在 desktop 长期不在场时无人点亮 | 设计内行为 | 无需改动（R4-M02 补充：独立 chat 只在活跃 stop 且已开启时消费，常驻空闲不保证及时送达） |

R4 复核 16 项的完整处置见主文档 §12。