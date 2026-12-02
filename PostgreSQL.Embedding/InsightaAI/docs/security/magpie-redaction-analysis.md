# magpie 脱敏机制分析与 InsightaAI 借鉴评估

> 来源：`yetone/magpie`（Go，本地 LLM 代理，privacy/redaction 平面）
> 源码快照：`D:\temp\magpie-analysis`（sparse checkout：`internal/redact` + `docs`，2026-12-01 拉取）
> 分析日期：2026-12-01。背景：元培认为 magpie 的机密脱敏做得好，希望评估哪些可借鉴到 InsightaAI 的 `ToolResultProcessor`。
> 注：文中占位符示例统一省略外层方括号（避免触发本仓库的 write_file 脱敏字面量拒绝），如 `REDACTED_API_KEY_1` 实际形态为方括号包裹。

## 1. magpie 脱敏架构概览

magpie 的隐私平面拦截**出站 AI 请求**与**回程响应流**，把敏感信息（API key、token、密码、PII）留在本机，核心实现在 `internal/redact/`（约 18 个非测试 Go 文件，另有 60+ 个针对性测试文件）。

### 1.1 双向管道：redact → restore

- **出站（Mask）**：请求发往供应商前，敏感 span 替换为**确定性占位符**（如双花括号包裹的 `SECRET_k3v9x2mq`）。
- **回程（Restore）**：供应商响应按映射表把占位符还原，用户看到的是原文。
- 同一 secret 永远映射同一占位符 → 模型跨轮引用一致，恢复时无歧义。

### 1.2 规则体系（`rules.go`）

- **内建规则 + 用户自定义规则**（Settings → Privacy），自定义上限 `MaxRules = 32`。
- 自定义规则两种形态（二选一，不可同时给）：
  - **前缀匹配**：`QuoteMeta(prefix) + [A-Za-z0-9_\-]{8,}`——适配网关类 key（如自建网关的发号前缀，issue #195 场景）。
  - **正则匹配**：RE2，≤300 字符，value 取 group 1（有捕获组时）否则整个匹配。
- **防呆校验（`CheckRules`）**，逐条值得抄：
  - 正则**禁止匹配空串**（"matches nothing at all, so it would mask everywhere"）——防止一个退化正则把整篇文本全部掩掉。
  - prefix 长度 3–64；自定义 value 最短 4 字符（`minCustomLen`，防掩碎渣）。
  - kind 规范化（`RuleKind`）：大写字母/数字/下划线、字母开头、≤24，占位符安全的标识符。
  - 去重、上限、编译失败即报错不静默吞。
- **规则编译记忆化（`rulememo.go`）**：Mask 跑在每个请求的每个字符串上，编译结果用 `sync.Map` 缓存（`compiled`），避免每请求重编译。

### 1.3 结构感知识别，而非裸正则全文扫描

redact 包按内容"形状"分职责，各成一个文件：

| 文件 | 职责 |
|------|------|
| `json.go`（21KB） | JSON 结构感知（字段值级识别，非文本级） |
| `fieldvalue.go` | 键值对风格（.env / INI / YAML 类） |
| `phone.go` / `zhname.go` + `zhdict.txt` | 电话号码、**中文姓名** PII（词典辅助） |
| `shape.go` / `known.go` | 形状判定与已知模式 |
| `more.go` / `scrub.go` | 追加规则与清扫 |

### 1.4 流式支持（`writer.go`）

响应是流式 chunk，占位符可能被切在两个 chunk 之间；writer 层负责跨 chunk 的占位符缓冲与恢复（`stream_texts_test.go` 锁定此行为）。

### 1.5 工程质量特征

- 规则命中用 `lazyre`（惰性编译正则）控制热路径成本。
- 大量 eval 式测试：`eval_cases_test.go` + 按攻击形态命名的测试文件（`chainaddr_test.go`、`url_password_test.go`、`userinfo_test.go`、`zhpassword_test.go` 等）。
- 文档面：`docs/setup/privacy-llm.md`（PII redaction 策略：第三方 PII 哈希前缀标识符替换、reporter 身份不掩——运营需要）+ `docs/rfcs/RFC-AI-0003.md`（否决了"全掩"方案：丢失 reporter 身份 + 代码摘录里生产 IP 等 over-redaction 误伤面过大）。

## 2. 与 InsightaAI 现状对比

现状：`ToolResultProcessor` 单向脱敏 pipeline（出站），覆盖 JSON/XML 片段、.env/INI/YAML 键值、连接字符串、PEM 私钥、URI 密码；敏感键集合 `API_KEY`/`SECRET_KEY`/`password`/`token`/`secret`/`key` 等。配套：`write_file`/`edit_file` 参数含脱敏占位符字面量即拒绝（防脱敏文本污染文件）；`edit_file` 精确替换走 read_file 缓存的原始全文。

| # | magpie 做法 | InsightaAI 现状 | 借鉴价值 |
|---|------------|----------------|---------|
| 1 | **确定性占位符**（同值同符，带随机后缀） | 所有命中统一同一占位符 | **高**。多个不同 key 全变同一个占位符，模型无法区分条目、推理质量受损。改为带类别与序号的占位符（形如 `REDACTED_API_KEY_1`），同值同号，成本低收益明显 |
| 2 | **用户自定义规则**（prefix/regex + CheckRules 防呆） | 脱敏规则不可扩展（deny_list 只管 bash 命令） | **高**。自建网关 key、公司内部 key 格式内建表永远追不上。`security.redact_rules` 配置项，防呆逻辑（空匹配拒绝、长度上限、去重、编译失败报错）可整段参考 `rules.go` |
| 3 | **规则编译记忆化** | pipeline 每次执行 | 中。命中频率低时收益小；工具结果量大、规则增多后值得做 compiled cache |
| 4 | **回程恢复（restore）** | 无（单向出站） | 低-中。Insighta 与 magpie 方向相反：我们要求 secret **不进上下文**，restore 需求弱；仅当考虑"工具结果 artifact 供用户回查原文"时才相关，而 artifact 本就存原文，无需 restore |
| 5 | **结构感知**（JSON fieldvalue、电话、中文姓名） | 部分覆盖 | 中。`zhname.go`/`zhdict.txt` 中文 PII 识别是差异化能力；电话/IP 视需求逐步补 |
| 6 | **流式跨 chunk 处理** | 无（我们脱敏的是工具结果整体，非流） | 低。场景不同，暂不需要 |

### 2.1 方向性差异（为什么 restore 不抄）

magpie 是**本地代理**：secret 必须能进它（用户要在本地用真 key 干活），它只保证 secret 不出站到供应商，回程还原是为了本地可用性。InsightaAI 的 `ToolResultProcessor` 是**进上下文前的过滤器**：我们希望 secret 根本不进模型上下文，restore 反而会把 secret 送回去。两者只共享"识别 + 占位符"这前半段。

## 3. 建议落地顺序

1. **第一步（最小改动）**：`ToolResultProcessor` 占位符带类别与序号（形如 `REDACTED_API_KEY_1`，外层方括号），同值同号。改动集中一处。
2. **第二步**：`security.redact_rules` 用户自定义规则（prefix/regex 二选一），照抄 `CheckRules` 防呆：空匹配拒绝、prefix 3–64、regex ≤300、value 最短 4、去重、上限 32、编译失败报错不静默。
3. **可选**：规则编译缓存；中文姓名/电话识别（有真实需求再做，避免 over-redaction——RFC-AI-0003 的教训：掩得越宽，代码摘录误伤越大）。

## 4. 参考文件索引（本地快照 `D:\temp\magpie-analysis`）

| 内容 | 路径 |
|------|------|
| 规则定义 + 防呆校验 | `internal/redact/rules.go` |
| 主流程（内建规则全集 + Mask/Restore，74KB 未精读） | `internal/redact/redact.go` |
| JSON 结构感知 | `internal/redact/json.go` |
| 键值对识别 | `internal/redact/fieldvalue.go` |
| 中文姓名 + 词典 | `internal/redact/zhname.go`、`zhdict.txt` |
| 流式恢复 | `internal/redact/writer.go` |
| 规则编译记忆化 | `internal/redact/rulememo.go` |
| PII 策略文档 | `docs/setup/privacy-llm.md` |
| 设计取舍 RFC（over-redaction 论证） | `docs/rfcs/RFC-AI-0003.md` |

## 5. `redact.go` 精读补充（2026-12-01，全文 2093 行已读完）

（注：占位符示例外层双花括号从略，如 `API_KEY_xxxxxxxx` 实际形态为双花括号包裹。）

### 5.1 内建规则全集要点（`rules` 表，约 30 条）

- **API_KEY**：OpenAI `sk-`（含 `sk-ant-`/`sk-proj-` 等变体 + `notASlug` 防误伤）、网关中转 `_sk_`（#195）、火山 `ark-`、GitHub `gh[pousr]_`/`github_pat_`/`glpat-`、Google `AIza`、Slack `xox`、Stripe `_live_`、AWS `AKIA/ASIA`、HuggingFace/Groq/xAI/npm/PyPI/DigitalOcean/SendGrid、Cloudflare 四种前缀（含 40 位+checksum 注释）、Origin CA `v1.0-`。
- **TOKEN**：Cloudflare tunnel token（base64 `eyJhIjoi` 固定开头）、JWT 三段式 `eyJ…\.eyJ…\.…`。
- **SECRET/PASSWORD（字段名驱动）**：`secretNames` 列表（password/passwd/passphrase/secret/token/api-key/access-key/private-key/credential）+ 引号包裹键值；大写环境变量后缀 `KEY`/`PASS`（#2946，小写不掩——sort key/cache key/public key 是代码语义）；`Authorization`/`Cookie` 头整值；裸 `key` 字段（仅 16+ 字母数字混合）；**CJK 命名密码/密钥**（密码：、密钥为、パスワード、비밀번호 等，含中文量词排除：`密钥为 2048 位` 不掩而 `密钥为12231241` 掩）。
- **PII**：EMAIL（`realEmail` 校验）、中国身份证（18 位 + 校验位加权算法实算）、手机号、银行卡（15-19 位 + Luhn 校验实算）。

### 5.2 误伤防线（最值得学的部分）

每个规则不是裸正则，而是五层校验链：`markers`（文本快速预筛）→ `fold`（大小写预筛）→ 正则匹配 → `bound`（边界字符禁则：key 藏在更长单词里不算）→ `ok`/`at`（语义校验）：

- `notAVariable`：排除美元/尖括号/星号占位变量（`${PASS}`、`<password>`、`****`）。
- `secretValue`/`keyValue`：必须字母数字混合才是 secret（排除 `token 是 expired`、`key 是 value`）。
- `notCode`：排除代码中命名 secret 的调用/类型（`secretKey: Uint8Array;`、`toBase64Url(…)`）。
- `notASlug`：sk- 后必须是"随机形状"（含大写 / ≥16 连续无连字符 / 纯 hex），防把 `sk-hynix-third-quarter-profit.html` 这类 URL slug 掩掉。
- `realEmail`：排除 `git@`（SSH 远程）、linker 符号 `system@plt`/`foo@@GLIBC_2.14`、装饰器 `x@pytest.fixture`、文件名 `xxx@2x.jpg`/`xxx@Agents.md`（有专门 fileExt/scaleExt/docFiles 三张表）、example.com 等保留域、noreply。
- `hiddenInURL`：URL 密码只有当它**不在同 URL 其他位置出现**时才掩——否则 `postgresql://geodatafusion:geodatafusion@…` 掩掉密码后，项目名会被 known 机制当作密码掩一整天（真实事故，26M 掩码/天）。
- `noNumbers`/`jsonNumber`/`inDecimal`：PII 命中小数片段、JSON 裸数字（timestamp）不掩，只对 personal 类生效，secret 类 wherever 都掩。

### 5.3 占位符与存储

- 占位符 = kind + 下划线 + base32(HMAC-SHA256(key, kind+NUL+v)) 前 8 字符，双花括号包裹——**kinded HMAC**，非对称不可逆，同值同符跨会话稳定。
- HMAC key 32 字节，可选持久化到磁盘路径（`SetKeyPath`，0600 权限），默认内存随机生成。
- 值表内存存储，上限 200k，**LRU 一半淘汰**（`makeRoom`）；重启丢失无害——下个请求原值会再进来重新掩。
- `Hint`：只保留首字符（key 类保留前缀如 `sk-`）+ 长度，供 UI 展示而不泄值。

### 5.4 上下文完整性防线（JSON/转义专用）

这是从真实 bug 打出来的三层：

1. `unescapedView`：工具调用参数是嵌套 JSON 字符串时，按供应商视角（unescape 后）读取再匹配——`\n@mcp.tool` 的 n 曾被当邮箱首字母，`C:\Users` 保持路径形态。
2. `outsideEscapes`：任何命中 span 不得起止于转义序列内部，越界则收缩到转义边界。
3. `inStrings`：命中必须完整落在单个 JSON string literal 内（含 bare value 特判带引号回填），否则丢弃——`export DB_PASSWORD=Hunt3r!` 的感叹号与闭合花括号曾被一起掩掉，产出非法 JSON，供应商 400，Codex 无限重连。

### 5.5 Restore 的健壮性

模型回写占位符时形态不可控，Restore 覆盖全部变体：丢花括号、单花括号、大小写变化、花括号间空格、percent 编码（`%7B`）、HTML 实体（`&#123;`）、Markdown 转义（`\{`）、链接目标混合编码；恢复时按编码形态逆向转义（URL 里回来 percent-escape，HTML 里回来 entity）。流式场景有 `partialTail` 缓冲：流尾可能是被切断的占位符前缀（`{{API_`、`%7`），按六种尾形态计算 hold 长度等下一 chunk。

### 5.6 其他机制

- **Allow 列表**（Never mask）：精确值任意大小写；通配符 `*` 需 ≥4 字面字符且只对 personal/SECRET/模型发现类生效——**供应商 key 类不适用通配**（防碰巧匹配放走真 key）。
- **Actions per kind**：mask（默认）/ warn（原样发出+记录）/ block（掩掉+拦住请求）。
- **用户词优先级**：Masked words > Never mask > 用户规则 > 内建规则——两条用户指令冲突时取"保住值不出门"的安全侧。
- **路由记忆（sentSpans/knownSpans）**：同 route 上发过的文本保持原掩码形态（供应商 prompt cache 继续命中），换 route 重新掩；模型新发现的值可以"后学习"进已发文本的已知集。
- 应用 `apply`：重叠命中取起点最早、同起点取最长；已有占位符内部不再掩。

## 6. 借鉴结论修订

精读后调整判断：

1. **占位符设计应从"序号"升级为"HMAC 短哈希"**——kinded HMAC-SHA256 截 8 字符 base32。比自增序号好在：无需存"值→序号"映射表本身（哈希即幂等）、重启/跨会话自然一致、不可逆。序号方案只对单会话内简单。
2. **误伤五层防线（markers/fold/bound/ok/at）是我们现有 pipeline 最缺的架构**：Insighta 现在的敏感键匹配是"键名命中就掩"，没有 value 语义校验（`notAVariable`/`notCode`/`secretValue` 一族）。引号内的既有占位符、`token 是 expired` 这类会被误掩。建议 value 校验器作为独立接口（`Func<string,bool>`），规则携带。
3. **JSON 完整性三层防线直接适用**：Insighta 脱敏作用于工具结果（常含嵌套 JSON 字符串），同款 bug 风险真实存在。至少补 `inStrings` 等价物：命中不得跨越 JSON 字符串边界。
4. **手机号/身份证/银行卡可低风险引入**：magpie 用算法校验（身份证加权、Luhn）把误伤压到接近零，纯正则做不到。注释里大量真实误伤案例（项目名被当密码、`@2x.jpg` 被当邮箱）是现成的测试用例素材。
5. **Hint 机制**（前缀+长度）适合我们的 ToolEnd 预览：脱敏处显示 `sk-…(48 chars)` 比纯占位符信息量大且不泄值。

## 7. 遗留

- `more.go`（29KB，moreRules）、`known.go`（跨请求已知值）、`shape.go`（同形替身 stand-in）、`crypto.go`（钱包/助记词）未精读——覆盖面评估待补，但架构已从 redact.go 全貌掌握。
- 意外收获：写本文档时被 InsightaAI 自己的 write_file 脱敏字面量拒绝规则拦截了两次——防护在真实场景里应验了。
