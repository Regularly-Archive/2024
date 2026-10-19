总体结论：**需修改后实施**（设计主干方向可行，但重启恢复、失败闭环、参数格式三处存在硬缺口，先补齐再动手）

---

### Blocker

**B1. 「每次 prompt 显式带 --model/--thinking」的不变量在桌面重启后不成立，且设计没有任何恢复步骤。**
设计要点 1 声称"UI 是权威……每次 prompt spawn 都显式带 `--model`/`--thinking`，不依赖 CLI 解析链兜底"，但步骤 C-9/D-13 的 selection 只存在于 bridge 内存（`RunEntry.selection`）。重启后 `runs` Map 清空，`registerHandle`（§2 L115）只预注册 `insightaSessionId`，没有任何步骤从会话持久态读回 model/thinking 去 seed selection。结果是：重启后不碰选择器直接发消息 → spawn 无 `--model/--thinking` → 实际走 CLI 解析链，与"UI 权威"的设计前提相反；实弹④"重启 resume → 选择仍在"在实现里没有对应代码路径，只有验证项。
依据：§1 设计要点 1、实施步骤 C-9/D-13、§2 L35-44（RunEntry 无 selection 初值来源）/L115、§1 实施步骤 F 实弹④。

**B2. thinking 的解析链未在材料中确认，B1 的兜底不成立。**
材料只给出模型侧解析链"run 覆盖 > 会话 `model_overrides` > 全局 `model_defaults` > 主模型"。`sessions update --thinking X` 是否写入 `model_overrides` 的 thinking 槽、以及 `run` 不带 `--thinking` 时是否同样按该链回落，均未实测确认。若 thinking 不参与该链，则"用户在会话中选 `deep` → 重启后无 `--thinking` → 落回模型默认"，档位选择静默丢失，而这正是设计要点 2「防止重启 resume 后选择丢失」的补写机制要解决的问题——补写的数据却可能读不回来。
依据：§1 设计要点 2、实施步骤 D-12/D-13、契约段（仅描述 model 解析链）、实弹④。

**B3. D 的失败闭环不闭合：update 失败时 UI 回滚了，bridge 内存没回滚；补写失败无出口。**
步骤 D-13 表述为"有 kernelId → update + 内存"，顺序未定。若先写内存再 await update、update 抛错（CLI exit 1），renderer 的乐观回滚只恢复自己的 store，bridge 内存仍留着失败的新值 → 下次 prompt 依旧带失败的 model/thinking，UI 与实际永久分叉。另外步骤 2/13 的 `run.started` 补写发生在 `wireRun` 订阅回调内（§2 L151-170），是异步 fire-and-forget：既无 try/catch 出口、也无 rollback 对象（非用户操作触发），失败后"防丢失"的 update 永远没落盘，且不会有任何提示。
依据：§1 设计要点 2、实施步骤 D-13、§2 L151-170（订阅内回填）、§4（renderer 乐观回滚仅覆盖 store）。

---

### Major

**M1. 关于 `--model` 参数格式的关键假设未实测。**
步骤 C-8/10/12 里 `selection.model` 用 `"provider/modelId"` 拼接（`setModel → setSelection({model: "provider/modelId"})`），同时步骤 B-6 规定 `label = modelId`。CLI 契约段只说明 run 支持 `--model`，没有给键格式。`run --model` 究竟接受 `provider/modelId` 还是裸 modelId（或两者），直接决定整条链路是否生效——实弹①只断言"spawn 带上 `--model`"，不验证 CLI 是否接受并生效，属于假验证。实施前必须补一次真实调用采样。
依据：§1 实施步骤 B-6/C-8/C-10/D-12、契约段、实弹①。

**M2. 「default / 未选」的持久化语义未定义，用户选 default 无法覆盖历史 override。**
CLI 语义：`--thinking default` = 恢复模型默认。若步骤 D-12 在用户选 default 时选择"省略 `--thinking`"，则历史 `model_overrides.thinking` 残留，resume 后落回旧档；若发送 `--thinking default` 才是清除。同理"模型/档位只传其一"时另一参数必须明确省略（保留）而非传空。设计没有给出参数拼装规则表。
依据：契约段（`--thinking default` 官方语义=清除）、§1 实施步骤 D-12/D-13、已知边界 3。

**M3. 脏值入口未全部收敛：快照/切换路径上的非法档位会让首条消息直接失败。**
`createSession` 的 selection 快照来自 renderer draft（§4：`promoteDraft()` 传 `thinkingLevel`）与存量 ui-state；clamp/迁移只在 renderer 侧（步骤 A-3、边界 3）做，backend 侧无白名单。一旦 'medium' 之类旧值穿透到 `setSelection` → spawn `--thinking medium` → 按契约 exit 1，用户看到的是"第一条消息就报错"。步骤 C-10 只描述拦截行为，未含参数校验。
依据：§1 实施步骤 A-3/C-10、已知边界 3、§3 L119-136（createSession 现状忽略 options）、契约段（非法档位 exit 1）。

**M4. 新拦截的作用域判定缺失：pi 会话会穿透被吞掉。**
§3 的既有模式是每个拦截先判 `isInsighta(sessionId)` 或 `enabled()`（如 prompt，L151-156）。步骤 C-10 只说 `setModel → setSelection`、`setThinkingLevel → setSelection`，未声明这两个拦截按 handle 前缀/`enabled()` 分流。`INSIGHTA_BACKEND=0` 回退或混合场景下，pi 会话的 setModel/setThinkingLevel 会被静默丢弃。
依据：§3 L119-136、L151-156（既有判定模式）、§1 实施步骤 C-7/C-10、已知边界 1。

**M5. `listModels` 全局拦截与已知边界 2 冲突，且字段契约不明。**
设置页 ProvidersPanel"仍读 pi 数据源"（边界 2），但 `listModels` 是全局 IPC 拦截（步骤 B-7）。需确认 ProvidersPanel 是否复用同一通道——若是，它会拿到 Insighta 目录，与自己的 provider 数据源错配，且 pi 侧消费的 `AvailableModel` 字段（材料未列出完整字段集，步骤 5 只改注释）缺失时可能渲染为空或报错。
依据：§1 实施步骤 B-7、A-5、已知边界 2、§4（IPC 通道复用）。

**M6. model-catalog 组装规则有信息缺口，且 `authed` / `imageInput` 两处判定是错的。**
(a) `enabled=false` 过滤、`hasReasoning`、`isPrimary` 来自 `config model list --json`，但该 JSON 是否含 provider 归属未知；`config provider list --json` 含 `state` 字段而组装规则完全未用它，跨两命令的 join 规则（如何把 model 映射到 provider、同名模型怎么办）未定义。
(b) `authed = apiKey 非空`：OAuth/无 key 的 provider 会被误判为未认证，进而落到 fallback 末尾或被隐藏，而它其实可用。
(c) `imageInput` fail-open 与 §3 L151-156 直接矛盾——insighta 会话 prompt 明确 `throw new Error("Insighta 会话暂不支持图片输入")`，fail-open 只会把"支持图片"的错误信息暴露给用户，应当 fail-closed（或全部置 false）。
依据：§1 实施步骤 B-6、契约段（provider list 含 apiKey/state）、§3 L151-156。

**M7. renderer fallback 让「不选 → 主模型」路径实际不可达。**
§4：`loadModels()` fallback 顺序为 显式选择 → `models.find(m.authed)` → `models[0]`，选中后会成为"当前选择"，而步骤 C 下 prompt 一定显式带 `--model`。也就是说默认情况下 spawn 永远带参，CLI 主模型兜底只在 catalog 为空时发生。步骤 B-6 用"`isPrimary` 排首位（loadModels fallback 自动兜到主模型）"来间接保证，但这依赖 `find(authed) === primary`，一旦主模型 `authed=false`（见 M6(b)）就会漂移到 `models[0]`，与现状表"不选 → 主模型"的承诺不一致。
依据：§1 现状与缺口表（"不选 → 主模型"）、实施步骤 B-6、§4（fallback 顺序）。

**M8. 档位常量只有 5 项，但「数组顺序语义」没定义，而多处逻辑依赖有序。**
`THINKING_LEVELS` 定为 `default/fast/off/balance/deep`——`default`（跟随模型默认）被混进显式档位序列，且 `off` 排在第三。而 `clampThinkingLevel` 的"就近向上/取 supported 最高档"、`ThinkingSlider` 的渲染顺序、边界 3 的"就近向上收敛到 deep"都隐含数组是有序且档位语义同质的。按当前顺序：`default` 到底算不算一档、slider 是否会把"跟随默认"显示在 `fast` 之前、clamp 的"向上"是什么方向，均未定义。
依据：§1 实施步骤 A-1/A-3、已知边界 3、§4（`clampThinkingLevel` 取 supported 最高档、ThinkingSlider 数据驱动）。

**M9. B 的引用面清单明显不全。**
步骤 A-1~A-5 只列了 shared/thinking.ts、backend/model-prefs.ts、renderer/lib/thinking.ts、i18n、session.ts 注释五处。7→5 档是跨包类型变更，至少还需覆盖：IPC 参数校验（main/ipc/sessions.ts 是否按档位白名单校验）、会话元数据序列化/导出、测试 fake 数据、旧 ui-state 迁移常量、任何以 `THINKING_LEVELS` 长度/索引为准的逻辑。实施前应给出全仓 `THINKING_LEVELS|isThinkingLevel|ThinkingLevel` 的 grep 清单，而不是靠列点回忆。
依据：§1 实施步骤 A-1~A-5、§4（model-prefs 使用 shared 的 isThinkingLevel）、实施步骤 A-5（"注释更新"暗示字段语义变更会外溢）。

---

### Minor

**m1. 首条消息的调用顺序是个隐含前提。** draft 必须先 `createSession` 再 `prompt`：selection 快照只在 createSession 拦截中写入，且 `cwds` 也只在 createSession 写入（§3 L116-136），而 prompt 用 `cwds.get(sessionId)`。若存在 draft 直接 prompt 的路径（§2 L75-94 的 `sessionId || randomUUID()`），首条消息会同时丢掉 selection 和 cwd。
依据：§2 L75-94、§3 L116-136。

**m2. resume 会话的 cwd 未说明。** `openSession`（§3 L171）只做 registerHandle 预注册，是否写 `cwds` 未提；重启 resume 时 prompt 会落到 `defaultCwd`。B1 修复时应一并确认。
依据：§3 L171 注、§2 prompt 的 cwd 用法。

**m3. setSelection 需串行化/去抖。** 快速连续切换会并发多个 `await sessions update`，落盘顺序可能与用户操作顺序相反，最终 override 与 UI 不一致（与 B3 同源但独立于失败路径）。
依据：§1 实施步骤 D-13。

**m4. 内存生命周期未定义。** `closeSession`（L164）/`deleteSession`（L240）均未提清理 selection；同一 kernelId 可同时被活跃 run handle 与 openSession 预注册 handle 引用，两条 selection 可能分叉并互相覆盖 `model_overrides`。
依据：§2 L35-46、§3 L171/L240。

**m5. 删除 `InsightaBridgeOptions.thinking` 需同步清理测试构造点。** 另需注意 `RunEntry.selection` 对"未走 createSession 的直连 prompt handle"没有初值来源。
依据：§2 L75-94、§4（bridge 构造未传 thinking）、实施步骤 C-9/F。

**m6. 双套常量的残留成本可接受，但要注意批次。** 保留 `PI_THINKING_LEVELS` 仅用于 model-prefs 脏值过滤是合理折中；但若 Phase 2 subagent 也要切 Insighta，模型来源与档位会同批再迁一次，建议现在就把 model-prefs 的"pi 语义"标记（命名/注释）做足，避免 Phase 2 再改一次同名常量。
依据：§1 实施步骤 A-1、已知边界 4。

---

### Note

**n1. i18n 按 5 档 keyed 后，pi 回落路径的档位标签会 lookup miss**（`max`/`medium` 无文案）。边界 1 已声明"不保真"，但需要确认 `enabled()` 是环境变量开关还是运行时健康降级——若是后者，"废弃通道"会在线上静默变成错乱 UI，而不是根本不会发生。
依据：§1 实施步骤 A-4、已知边界 1、§3。

**n2. 实弹清单缺失败路径与回落路径，正好覆盖本评审的重点 C/D。** 建议补：⑤ 非法档位/非法模型 → update 失败时 UI 回滚**且** bridge 内存一致；⑥ `INSIGHTA_BACKEND=0` 下三个新拦截不炸且 pi 会话功能不回归；⑦ 非推理模型（`thinkingLevels=["default"]`）锁定态下发消息不传非法档；⑧ 重启后不动选择器直接发消息，比对 UI 显示模型与 CLI 实际生效模型一致；⑨ 设置页 ProvidersPanel 与 ModelPicker 的模型列表差异是否引发用户报告。
依据：§1 实施步骤 F（现仅 ①-④）、本材料评审重点 C/D。

**n3. 测试项建议加一条"档位引用面"守卫**（例如断言 `THINKING_LEVELS` 的消费点集合），否则 7→5 档这类跨包常量变更下次还会靠人工回忆（见 M9）。
依据：§1 实施步骤 F（测试清单）。

---

## CLI 契约补测（2026-10-16，元培拍板后由 Insighta 执行）

样本：`run --model mimo/mimo-v2.6-pro --thinking {default,off}` 两组会话 + resume 对照。判据：会话 JSONL 中 `thinkingDelta` 事件数（wire 层证据）。

| # | 测试 | 结果 | 关联评审项 |
| --- | --- | --- | --- |
| 1 | `sessions update --sessionId X --thinking off` | 落盘 `model_overrides.primary.thinking: "off"` ✓ | B2 |
| 2 | resume 不带 `--thinking`，会话有 override | 0 条 thinkingDelta —— **回落链成立** | B2 关闭 |
| 3 | resume 不带 `--thinking`，会话无 override | 2 条 thinkingDelta —— 模型默认，行为自洽 | B2 |
| 4 | `run --model mimo-v2.6-pro`（裸 modelId） | 拒绝 exit 1：`Model 'mimo-v2.6-pro' (source: run --model) is not configured in models.json` —— 只认 `provider/model` 完整 key | M1 关闭 |
| 5 | `sessions update --model 'bad/model'` | 拒绝 exit 1，同样报错格式 | M3（CLI 侧） |
| 6 | `sessions update --thinking medium` | 拒绝 exit 1：`Unknown thinking level 'medium'` | M3（CLI 侧） |
| 7 | `sessions list --json` 投影 | 有 override 时输出 `thinkingLevel` 与 `model`（完整 key）；无 override 时省略 | B1 seed 数据源就绪 |

### 新发现：`run --thinking` 的持久化不对称（B1 修复方案的决定性输入）

- `run --model X` 创建会话 → `model_overrides.primary.model` **落盘** ✓
- `run --thinking off` 创建会话 → 持久态**无 thinking 字段** ✗（对照 #1，仅 `sessions update` 落盘）

后果：`run --thinking off` 创建的会话，跨进程 resume 不带参时 off **静默丢失**、回落模型默认——CLI 自身的 resume 正确性问题，不依赖桌面场景即成立。

修复方向（待元培拍板）：CLI 侧对称落盘（`RunApplication` 新会话/会话分支把 `--thinking` 写入 `model_overrides.primary.thinking`，与 `--model` 同路径）；桌面 bridge 的"每次显式带参 + 重启从 sessions list seed"策略在此之上依然成立。
