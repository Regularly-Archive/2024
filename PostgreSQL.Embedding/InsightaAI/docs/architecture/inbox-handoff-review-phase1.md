# Inbox Phase 1 双人交叉 Review 报告

**审查对象**：`codex/inbox-handoff` @ `2dedc34`（feat(inbox): deliver passive session handoffs and subagent notifications，1296 行：Inbox 核心 4 文件 + chat/run 接线 + 存储/委派扩展 + 267 行测试）
**基线**：`research/desktop-ui` @ `5727b0b`
**日期**：2026-12-16
**分工**：Insighta = 设计契约层（主文档 v1.2 / W2 拍板 / 时序反例 / 恢复语义）；pi-coder (glm-5.3-flash) = 代码实现层（并发/资源/JSON 契约/测试质量），报告分段落盘于其子代理会话 jsonl
**pi 结论**：approve（0 Major / 13 Minor / 11 Nit）；**合并结论：approve，带 1 项必修 + 4 项追认**

---

## 一、契约符合性确认（Insighta）

以下逐条对照设计文档 v1.2 与 W2 拍板，确认实现忠实：

1. **W2 锁红线 ✓**：`InboxFileLock` 共享模式 open（FileShare.ReadWrite）+ LockFileEx 字节区间锁（FAIL_IMMEDIATELY|EXCLUSIVE）+ 锁文件零字节 + 内核兜底崩溃释放——与 2026-12-15 拍板完全一致；并有实弹级测试（外部进程真持锁 → 杀进程 → 重新获取成功）。
2. **锁顺序 ✓**：Publish(target→id) / Receive(session→id) / Delete(session→target→id) 全序无环，无死锁。（pi 独立推演同结论）
3. **全局幂等 ✓**：`HasPublished` 扫描**所有** endpoint × 类型目录，匹配 queued/done/failed/dead/receipt 全部后缀——符合 M07「全域查找」判决（非 target 局部），且有跨 target 重发测试锁定。
4. **两阶段投递 ✓**：intent(Received:false) → 原子 append → Received:true → done；两个崩溃窗口（append 后未确认 / intent 后未 append）均幂等收敛且都有测试。恢复复用同一 Message.Id，避免历史重复。
5. **原子发布 ✓**：tmp(CreateNew) + Flush(flushToDisk:true) + File.Move；收据走 AtomicFile.Replace（tmp+rename 原子替换）——批次接收记录 tmp+rename 纪律（E6c）落实。
6. **防改名重放 ✓**：信封校验 `Id == fileId`（文件名绑定），同 id 需走幂等路径而非改名重发。
7. **注入缓解链 ✓**：默认 JSON encoder（尖括号转义，无法闭合 reminder wrapper）+ system-reminder 包裹 + 准入闸（ask/allow/refuse）三层。残余风险见「澄清项」末条。
8. **fail-closed 确认 ✓**：session_send 未获「Send」确认不发布；IPC ask 超时降级 UnansweredNote 也不发布；FullAccess/无确认通道场景不注册该工具——与 StopCheck「Default=有人」判据一致。
9. **reparse point 防护 ✓**（加分项）：目录枚举跳过 reparse、关键路径 EnsureRegular 拒绝符号链接——本地威胁模型纵深防御。
10. **BOM 防御 ✓**：ReadJson 读前剥 BOM——SessionTodoStore 同族问题在此预防御。

---

## 二、必修项（合并前处理）

### M-1（PI-Mi9）ad-hoc 子代理继承 session_send —— 唯一与交互架构假设相抵触

- **位置**：`CliSubagentDelegationHandler.cs:184`（全池克隆 `ToolNames = [.. template.ToolRegistry.GetRegisteredToolNames()]`）× `CliAgentRuntime.cs:88`（投影只减委派族）
- **问题**：chat Default / run IPC 场景主池已注册 session_send → ad-hoc 子代理（缺省克隆）拿到它。子代理是 ParallelToolExecution=true 的无人值守分支：(a) chat 场景直接 AnsiConsole 弹 TerminalAskUi——不经 TerminalSubagentChannel 审批透传队列，并发分支多 ask 抢终端（#49 同族病灶）；(b) IPC 场景 ask 无 origin 标记，宿主无法区分来自子代理。命名子代理因 descriptor 白名单天然不含 ✓。
- **修法**：`CreateSubagentToolPool` 的 Except 集合加入 `session_send`（与委派族同层结构性排除），一行改动。

---

## 三、元培追认项（Codex 替做了决定，需拍板）

| # | 问题 | 背景 |
|---|---|---|
| R-1 | **参数固化**：租期 10min（Lease）、积压 32/endpoint、正文 8KiB、整封 64KiB、每次 resume 最多 4 封、Summary 200 runes | 全部采用主文档【建议，待拍板】的建议值直接施工。需追认或调整；拍完顺手清主文档锚点。 |
| R-2 | **config.json 不存在 → 默认 allow**（HandoffInbox.GetInbound） | Phase 1 便利优先。生产姿态是否默认 ask（宁可重问，与 SessionToolPermissionStore「宁可重问」哲学一致），需拍板。 |
| R-3 | **SendAsync 临界区含 SQLite 查询**（HandoffInbox.cs:79-82，target+id 双锁内查目标/发送方存在性） | 设计「发布临界区只含文件操作」被放宽。SQLite 快速读实践无害；挪锁外会失去与 DeleteSession 的互斥（TOCTOU）。pi 同判（Mi2）：保留现状 + 注释声明互斥换益。≈PI-Mi2。 |
| R-4 | **同会话 double-open 被拒**（chat 第二个 resume AcquireSession 失败 → exit 1） | 防并发写历史的收益 vs 旧多开工作流的打击面。行为变化需知情确认。run 侧失败落优雅 failed 事件 ✓。 |

---

## 四、Minor（可增量修，每条可独立成 commit）

### Insighta 侧

| # | 位置 | 问题 |
|---|---|---|
| D3 | JsonlMessageStore.AddMessageAtomicallyAsync | **无 id 幂等 + last-writer-wins**——正确性押在「调用方持 session 锁」接口注释上；IMessageStore 默认实现静默降级 AddMessageAsync（未来 Postgres 实现忘覆写即失去原子性）。建议契约钉死 + 注释强制声明。 |
| D6 | HandoffInbox.cs claim 命名 | claim 格式 `.json.claim-cli-{ts}-{guid}` 与设计 M05 `{c}-{ts}-{epoch}` 有出入（功能等价，命名偏差）。≈PI-N1 魔法数字同源。 |
| D7 | HandoffInbox.HasPublished | 锁内全域扫描 O(所有 endpoint×文件)；且 done/failed/dead 终态文件永久累积（PI 第一段 Mi1 同点，最终总表未列）。Phase 1 规模可接受，建议注释记 Phase 2 清理与优化边界。 |

### pi 侧（13 项）

| # | 位置 | 一句话 |
|---|---|---|
| PI-Mi1 | HandoffInbox.cs:167-169 | 判重兜底依赖 Source 字段存活（system_injection 过滤）——MessageConverters 映射已验证正确（MessageConverters.cs:48-51），建议再加 messageId 集合比对，不依赖 Source 存活 |
| PI-Mi2 | HandoffInbox.cs:117-121 | 锁内 DB 查询放大持锁窗口 → 见 R-3 |
| PI-Mi3 | HandoffInbox.cs:160/239 | endpoint 目录本身缺 reparse 检查（内部都查了，入口漏对称一行 EnsureRegular） |
| PI-Mi4 | HandoffInbox.cs:57-60 | self-send 检查在 envelope 构造后（白耗两次 CSPRNG）；前移 + IsValid 加双防线 |
| PI-Mi5 | HandoffInbox.cs:282-288 | ListPendingAsync 无锁枚举，注释声明尽力而为快照 |
| PI-Mi6 | SessionSendTool.cs:73-78 | 非字符串参数走异常通道与内容校验错误不可区分，建议结构化 FromError |
| PI-Mi7 | SessionSendTool.cs:45 | 审批 preview 不截断 8KiB body（终端确认 UI 被刷爆），建议前 200 字符 + 省略号 |
| PI-Mi8 | InboxCommand.cs 全文件 | i18n 欠账（全英文字面量，项目惯例 CliStrings/resx 双语）——记 TODO 防 mojibake 教训重演 |
| PI-Mi9 | → **M-1 必修** | — |
| PI-Mi10 | HandoffInbox.cs:180-183 | 畸形 receipt 抛 IOException「held for recovery」但**全 CLI 无工具可查看/修复**，chat 侧无 catch 裸传，错误消息不带文件路径——会话可能被一条损坏收据永久锁死 |
| PI-Mi11 | JsonlMessageStore.cs:36-59 | 全量重写历史文件（每封一次，成熟会话 MB 级 ×4/resume）——注释记性能边界 |
| PI-Mi12 | ChatApplication.cs 新建分支 | acquire 失败留孤儿会话（已落索引但弃用，#54 同类温床）——注释声明 |
| PI-Mi13 | ChatApplication.cs ExecuteAsync | acquire lambda 只 catch IOException，UnauthorizedAccessException 裸奔崩栈；run 侧 catch-all 兜住 ✓ |

---

## 五、Nit（风格/代码味，随手清）

| # | 内容 |
|---|---|
| PI-N1 | 魔法偏移 26/31/38 散布三处 → 提常量 UlidLength/QueueSuffixLen/ClaimPrefixLen（≈Insighta D6） |
| PI-N2 | TryAcquire 每次调用 CreateDirectory×2 + GetAttributes → 构造函数建一次 |
| PI-N3 | PropertyNameCaseInsensitive=false 的匹配语义建议注释说明（行为正确、排障体验差） |
| PI-N4 | .lock 空文件永不删除（可接受，Phase 2 一并考虑） |
| PI-N5 | Dispose 不检查 UnlockFileEx 返回值（句柄关闭兜底释放 ✓，建议 Debug.Assert） |
| PI-N6 | --id 无 CLI 层预校验（笼统错误消息） |
| PI-N7 | inbox list 输出格式与项目命令面前缀符号风格不一致 |
| PI-N8 | summary schema 描述 "200 characters" 实为 runes |
| PI-N9 | Project() TryParseExact("N") 格式漂移时静默 null，建议 else Warning 日志 |
| PI-N10 | 测试用 if (!IsSupported) return 静默跳过——非 Windows CI 覆盖率归零无感知，用 Assert.Skip/SkippableFact |
| PI-N11 | SendAsync reference Name 恒 "handoff document" 硬编码 |
| INS-N12 | ULID 正则字符类含 U 而 Alphabet 不含 U——校验比生成宽（无害，建议对齐） |

---

## 六、测试缺口（pi 按价值排序，Insighta 附议）

1. **claim 租期过期接管**（IsExpired 路径零覆盖——无收据 claim 租期内跳过/过期后被另一进程接管，**多进程模型核心语义**）
2. 畸形 receipt → IOException 行为（PI-Mi10 完全无测试锁定）
3. 畸形 envelope → .dead 与 target_mismatch → .failed
4. 容量上限四件套（32 队列 / 64KiB 整封 / 8KiB 正文 / 200 runes summary）
5. notify_parent 缺省/false negative case（现只测 true 路径）
6. PublishNotificationAsync 失败降级（通知失败不影响委派主结果）
7. AddMessageAtomicallyAsync 无尾换行补齐独立单测

**已有测试的强项**（正面确认）：两个 crash 窗口恢复都有测试；跨 target 幂等重发锁定；外部进程强杀锁恢复是实弹级；断言强度高（文件终态 + 存储内容 + LLM 请求内容 + agentUserPrompt 事件计数防重复注入）。

---

## 七、澄清项（审后确认非问题，防 Codex 重复怀疑）

1. **chat reconcileOnly 是文档化设计**——run 才消费（RunApplication.cs:221 显式 --session 分支），chat 只做已注入未 complete 的收尾（ChatApplication.cs:178）；continue-last 不消费（显式意图才收信），语义保守合理，建议 phase1.md 补一句。
2. **pi 排除的误报 ①**：InboxEnvelope 正则 `[0-9A-HJKMNP-TV-Z]` 逐段解析为 0-9|A-H|JKMN|P-T|V-Z 合计 32 字符恰好排除 I/L/O/U——**无缺 Q**（首字符 [0-7] 覆盖同理由位装配保证）。
3. **pi 排除的误报 ②**：PropertyNameCaseInsensitive=false 不破坏 round-trip——Web defaults 的 camelCase policy 反序列化侧同样生效。
4. **invocationId 恒为 Guid "N"**（CliSubagentDelegationHandler.cs:68）与 Project 的 TryParseExact("N") 一致；pi 场景 senderId 转 "D" 且 IsValid 接受 ✓。
5. **AddMessageAtomicallyAsync 行尾与 AppendLine 一致**；AtomicFile.Replace 的 tmp 命名不落入 queued 枚举；FileIoRetry 覆盖 Windows ACCESS_DENIED。
6. **残余注入风险声明**（非缺陷，知情项）：信封正文是 sender 自由文本，JSON 包裹 + 尖括号转义不是强边界——靠 ask/allow 准入兜底，Phase 1 可接受。

---

## 八、建议下一步

1. **M-1 立即修**（一行投影排除）+ 顺手带 PI-Mi10 / PI-Mi13（错误路径健壮性）
2. **R-1~R-4 交元培追认**——R-1 参数拍板完成后清主文档【建议，待拍板】锚点
3. 测试缺口按第六节排序补，**租期接管第一**
4. 全部落完后：构建 + 全量测试 + lint 三绿，然后实弹一把 `inbox send → run --session` 接收链路
5. 本报告与 pi 会话 jsonl（5344ee89ab76423498136d9756959f85）为 review 完整留档

*Review: Insighta (design contract) + pi-coder (implementation)，2026-12-16*
