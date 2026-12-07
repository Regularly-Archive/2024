# 多模态支持设计：图片内联与自适应路由

- 状态：**草案 v1.2（2026-12-07 条件复核 + pi-coder 交叉 review + 业界对照 + desktop 输入侧核查后更新）**——依赖全部就绪；A1 事件形态 + RunStreamAsync 签名已拍板（§1.4/§4.1）；A2 desktop 三条线（输入桥接 / 回放渲染 / 合入节奏）方案已定（§1.4/§5.7）；null 能力策略经 pi review 修正为 fail-visible（§3.2）；业界对照确认路径传递是主流形态（§1.5）；pi findings 全部处置（§8.1 处置记录）。**core 侧可开工**；desktop 侧 handlePaste 增强可先行，其余依赖 core v1 的 run 协议字段；desktop choke point 行为确认是 core 合入 desktop 渲染的前置条件
- 日期：2026-10-28（v1.0）/ 2026-12-07（v1.1 复核）
- 范围：`InsightaAI.Agent`（Agent / VisionService）、`InsightaAI.Agent.Cli`（RunApplication / AgentFactory / RunOptions / CliConfig）、`InsightaAI.LLM`（Message / ContentBlocks）、桌面对接契约
- 决策来源：2026-10-28 与元培讨论——利用已有模型能力声明链做 inline/sidecar 自适应路由，附件接口按类型路由，v1 限定图片；2026-12-07 元培发起条件复核，Insighta 逐项查证代码现状

## 1. 背景

### 1.1 现状：Sidecar 模式

图片处理走独立链路，不进入主对话：

```
用户提到图片路径 -> read_image 工具 -> VisionService 独立调用视觉模型 -> 返回文本描述 -> 文本进入主对话
```

VisionService.cs:8 注释明确：
> 图像不进入主对话，主模型无需多模态能力。

已有基础设施（**2026-12-07 复核更新**——较 v1.0 全部就绪且多项被后续开发加强）：

| 组件 | 位置 | 状态 |
|---|---|---|
| `ImageBlock` / `ImageSource` | `LLM/Models/ContentBlocks.cs` | 已定义；**三个 adapter（OpenAI / Anthropic / Gemini）全部支持**（Gemini 2026-11-30 工具调用修复时再次验证） |
| `ImageContent` | `Agent/Storage/StorageModels.cs` | 已定义，存储层支持 |
| **ImageBlock ↔ ImageContent 双向转换** | `Agent/Storage/Sessions/MessageConverters.cs:25/:83` | **已实现**（v1.0 误列为待实现，见 §5.5 修正） |
| **ImageBlock token 估价** | `Agent/Extensions/TokenEstimatorExtensions.cs:27/:46`（= 2000） | **已实现**（v1.0 未列入）——压缩阈值计算不会低估图片占用 |
| `ModelSelectionSet.Vision` | `Agent/Models/ModelSelectionSet.cs` | vision 槽位 |
| `DeclaresMultimodal(ModelEntry)` | `CliConfig.cs:563` | 返回 bool?；**活跃度较 v1.0 显著提升**：AgentFactory.cs:230/245（vision fallback 校验）+ RunApplication.cs:612-664（run 模型解析 §3.5）均在用 |
| `VisionService.LoadImageAsync` | `Vision/VisionService.cs` | 本地路径 + URL 加载、base64 编码，sidecar 链路在用 |
| 压缩层图片意识 | `TraditionalCompactStrategy`（StripImages） | 存在 |
| `Agent.RunStreamAsync(string input)` | `Agent/Agent.cs:643` | 只接收 string，不支持附件——**v1 主要改动入口，仍待改** |

### 1.2 问题

- **图片不进主对话**：agent 看到的是视觉模型的文字描述，不是图片本身。对于"看这张截图里的报错"这类场景，信息有损。
- **主模型多模态能力被浪费**：如果主模型本身支持 multimodal（如 GPT-4o、Claude 3.5 Sonnet），图片应该直接进主对话，不需要 sidecar 转文本。
- **用户无法主动发图**：当前只能由 agent 调用 read_image 工具，用户不能在消息中附带图片。

### 1.3 业界参考

**Claude Code**（inline 模式）：
- 拖拽 / 剪贴板粘贴 / 文件路径（@path/to/image.png）
- 图片转 base64，作为 ImageBlock 直接放进用户消息的 content blocks
- 支持 JPEG/PNG/GIF/WebP，自动缩放到 2000px 长边
- 图片进入主对话，主模型需要 multimodal 能力
- 非图片文件（PDF/docx）：CLI 直接拒绝 "binary file"，需外部工具转换

**Codex CLI**（inline 模式，issue #2221 已完成）：
- 扩展 @ 文件搜索检测图片
- 终端显示 [Image #1] 占位符
- base64 发送到 Vision API
- 图片进入主对话
- 非图片文件：@file 读取文本内容注入对话，二进制不支持

**Anthropic API**：
- 图片：`{type: "image", source: {type: "base64", media_type, data}}`
- PDF：`{type: "document", source: {type: "base64", media_type: "application/pdf", data}}`（独立 content block 类型）
- 文本文件：无特殊 block，读取内容后作为 `{type: "text"}` 注入

**主流模式总结——三层路由**：

```
用户附带文件
  |- 图片 (png/jpg/webp) -> base64 -> ImageBlock（需要 multimodal）
  |- 文本文件 (code/config/md/csv) -> 读取内容 -> TextBlock（任何模型）
  `- 其他 (pdf/docx/xlsx) -> CLI 拒绝，提示用工具转换
```

Claude Code 和 Codex 的 CLI 端都只做图片和文本两类，PDF 和二进制文档交给外部工具或 Web/Desktop 端处理。

### 1.4 2026-12-07 条件复核：四个新增对齐点（v1.0 未预见）

v1.0 成稿后两个月的架构演进引入了以下对齐点。**前三个需要在实施前拍板或补充设计，第四个只需显式声明**：

#### A1. `AgentUserPromptEvent` 形态（11-06 新契约）——**已拍板（2026-12-07 元培）**

用户消息权威事件 `AgentUserPromptEvent.Input` 是 `string`，进入公开事件流且是 desktop 渲染用户行的数据源。拍板结果：

- **事件新增 `Attachments` 字段**：`IReadOnlyList<string>?`（路径列表，与 `RunRequest.Attachments` 同形——desktop 传路径、CLI 负责加载编码，§5.7 既有决策）；可空 + 旧版生产者 null，additive 对 desktop 类型层安全
- LAN 实时流即可渲染 `[Image: screenshot.png]` 占位，无需等 messages.jsonl 回放
- `RunStreamAsync` 配套加 `attachments` 可选参数（见 §4.1，ct 前 + ct-last 惯例，元培拍板）
- 事件序契约不变：`runStarted → agentUserPrompt → agentTurnStart`

#### A2. desktop 配套（另库，输入侧 + 回放侧整体考虑）

**v1.2 扩充（2026-12-07 元培：考虑整体而非局部）**——desktop 是多模态 v1 的完整一环，不是回放侧的局部配套。三条线：

1. **输入侧现状与桥接**：desktop Composer 已有 images（base64）/attachments（路径）双通道，桥接方案已拍板——**base64 落盘为文件、协议只留路径形态**，翻译边界在 `aware-backend`（全景核查见 §5.7.1，桥接方案见 §5.7.2）
2. **回放渲染**：messages.jsonl 用户消息带 `ImageContent` 后，`InsightaMessageRecord` / `messagesToUIMessages`（PC 回放 + LAN 播种唯一 choke point）需认识 image content（约 0.5-1 天：类型识别 + 占位/缩略图渲染）+ sessions list 摘要附件占位 fallback
3. **合入节奏前置条件**：先确认 choke point 对未知 content 类型的行为（跳过还是炸），避免 core 先行产生桌面端打不开的会话

desktop 侧完整工作清单见 §5.7.2（5 项，其中 handlePaste 增强可先行、不依赖 core）。

#### A3. 能力声明链统一考量

v1.0 成稿时只有一条能力链；2026-09-08 思考控制引入了 `(adapter, model_id)` 键控的打包能力目录（`Assets/model-reasoning-capabilities.json`），vision 仍走 `CliConfig.models.*.vision` + `DeclaresMultimodal`——**两条能力声明链并存**：

- **v1 决策：不动**。DeclaresMultimodal 链有 run/AgentFactory 两侧活跃运行验证，route 决策继续依赖它（§6 关键不变量不变）
- 记档防分裂：若未来出现第三种 per-model 能力（如 audio/document），应先做能力目录统一设计（单一事实源），而不是再加第三条链

#### A4. 子代理边界（显式声明）

v1 附件**仅主代理**。结构上天然安全：`delegate` 的 task 是 string，`RunRequest.Attachments` 不进子代理路径，子代理 AgentConfig 无 handler 注入点。无需代码防护，仅需文档声明 + 实施时不给子代理装配 attachment handlers。

**结论（2026-12-07 复核）**：依赖项全部就绪，设计本体没有过时；A1 已拍板，A2 是 desktop 配套工作项，A3/A4 是记档与声明。条件成熟，可排期。

### 1.5 2026-12 业界对照：传入路径与降级策略（web 调研 + 内部五方资料）

| Agent | 图片入口 | 降级/路由 | 与本设计的对照 |
|---|---|---|---|
| Claude Code | 剪贴板粘贴（Ctrl+V / Alt+V Win）、拖拽、**prompt 内写路径**（模型用 Read 工具读） | 无降级（假设主模型 multimodal） | `@path` + read_image 工具同构；粘贴属交互终端形态（§非目标 v1 不做的决策被业界形态印证——那是终端/桌面 UI 层的事） |
| Codex CLI | `--image`/`-i` 参数、交互 `/attach`、粘贴 | 路由到 vision-capable 模型 | `--attach`（run）完全同构；内部协议 `{type:"local_image", path}` **传路径**；图片单轮有效，后续 prompt 不可见（除非重附） |
| Kimi Code | 剪贴板粘贴 + `@` 路径补全（仅交互终端模式，API endpoint 不暴露） | 无 | 模型配置 `capabilities = ["thinking", "image_in"]` ↔ `DeclaresMultimodal` 能力声明同构 |
| ZCode（智谱） | `attachmentsSummary` 字段（hook 事件带 `1:image:/path`）+ **附件落盘真实文件**（作者称「比预想更重要」）+ 智能粘贴 | `/vision` 命令固定路由到声明 image input 的模型（qwen3.6-plus），vision 回合 `allowed-tools` 只留 Read | **事件带附件路径 ↔ `AgentUserPromptEvent.Attachments` 同构**；vision 模型路由 ↔ vision 槽位 sidecar 思想同构（我们更自动：按能力声明自适应，无需手动命令） |
| DSH（DeepSeek Harness） | 对话附件、`analyze_image` 工具 | **发送前 fail-fast**（text-only 路由直接拒绝并点名模型）；社区 vision-proxy：字节只给视觉模型、主模型看文字描述 | vision-proxy ≈ sidecar 模式的业界独立演化；`analyze_image` ≈ read_image |

**三条关键印证**：

1. **路径传递是主流形态**——Codex 协议层传路径、ZCode 事件摘要带路径、Claude Code 路径写法。本设计 `RunRequest.Attachments`/事件字段传路径、CLI 侧加载编码的做法站得住。
2. **能力声明链是业界共识**——Kimi `image_in`、DSH `input:[text,image]` 均为声明式；但 DSH 社区教训直白：**「`input:[text,image]` is a claim, not a check」**——声明是声称不是检查，误声明会在 mid-turn 吃 400。这为 §3.2 的 null 策略修正和 §6 的毒性历史边界提供了实证。
3. **事件带附件摘要 + 权威形态分层**——ZCode 的 hook 事件摘要（瞬态、给实时 UI）与落盘真实文件（持久权威）分层，与本设计「事件 Attachments 瞬态 + messages.jsonl ImageContent 权威」的双通道同构（pi review m8 要求显式化，见 §8.1）。

**一条关键警告（DSH 实证毒性会话）**：强行让 text-only 模型收图 → endpoint 400 "not a multimodal model" mid-turn，此时消息已持久化，会话无限重试。这直接支撑两个设计决策：§3.2 v1 不做 mid-turn 降级（pi Q2）与 §6.1 的 `/model` 切换毒性历史边界（pi m7）。

## 2. 目标 / 非目标

**目标**

- 设计通用的附件接口（`IAttachmentHandler`），按文件类型路由，支持未来扩展。
- v1 实现图片附件处理器：图片作为 ImageBlock 进入主对话（inline）或经 VisionService 转文本（sidecar fallback）。
- 利用已有模型能力声明链（DeclaresMultimodal）做 inline/sidecar 自适应路由。
- 复用 VisionService.LoadImageAsync 的图片加载和编码逻辑。
- 会话存储支持 ImageBlock（存储层 ImageContent 已定义）。

**非目标**

- v1 不实现文本文件附件处理器（已有 read_file 工具覆盖该场景，用户主动附着的语义可在 v2 补充）。
- v1 不做 PDF/Word/Excel 等二进制文档支持。
- v1 不做剪贴板粘贴（跨平台实现复杂），只支持文件路径/附件。
- v1 不做图片编辑/标注。
- 不改变 read_image 工具的行为——它继续作为 agent 主动分析图片的入口，sidecar 模式不变。
## 3. 概念模型

### 3.1 附件类型路由

用户附带的文件按类型路由到不同的处理器：

```
用户附带文件
  |- 图片 (png/jpg/jpeg/webp/gif)
  |    |- 主模型 DeclaresMultimodal == true -> ImageBlock 直接进用户消息（inline）
  |    |- 主模型 DeclaresMultimodal == null -> 按 inline 走，失败可见报错（v1.2，见 §3.2）
  |    `- 主模型 DeclaresMultimodal == false -> VisionService sidecar -> 文本进用户消息
  |- 文本文件 (v2)
  |    -> 读取内容 -> TextBlock 进用户消息
  |- PDF (v3)
  |    -> API document block 或文本提取
  `- 不支持的类型 -> 拒绝 + 提示
```

### 3.2 图片自适应路由

```text
用户发图片
  |- 主模型 DeclaresMultimodal == true  -> 图片作为 ImageBlock 直接进用户消息（inline）
  |- 主模型 DeclaresMultimodal == null  -> 按 inline 走；API 拒收时失败可见报错（v1.2 修正：不做 mid-turn 降级）
  |- 主模型 DeclaresMultimodal == false，配置了 vision 模型 -> 走现有 VisionService sidecar
  `- 主模型非 multimodal，无 vision 模型 -> 报错（现有 VisionUnavailableReason 机制）
```

**v1.2 修正（pi-coder Q2，2026-12-07）**：null 能力的「乐观尝试 inline，失败降级 sidecar」原案**取消**，简化为「null 按 inline，失败可见报错」。理由：

1. 降级不是路由分支而是 **turn 级重试 + 已持久化消息替换**——ImageBlock 在 LLM 调用前已写盘（OnMessageAddedAsync），降级需 ReplaceMessagesAsync 换回文本重跑，状态机复杂度远超收益
2. 失败请求已把图发给主模型（计费），再发 sidecar 双份成本
3. 错误分类不可靠——区分「图片被拒 4xx」与「瞬时 5xx」需逐 adapter 错误载荷适配
4. 能力目录时代 null 已是少数（未知模型），Claude Code 同为 fail-visible；DSH 社区实证（§1.5）同样选择发送前 fail-fast

若未来数据表明 null 高频，v2 做「入口预检」（null 且 vision 已配置 → 直接走 sidecar）比失败降级便宜。副作用记档：mid-turn 400 后图片消息已持久化，切回支持多模态的模型即可自愈（毒性边界见 §6.1）。

**设计原则**：
- inline 是首选路径——图片直接进主对话，信息无损。
- sidecar 是 fallback——主模型不支持 multimodal 时，用 vision 模型转文本。
- 路由决策点在 Agent.RunStreamAsync 入口处，不在工具层。
- 能力声明是 claim 不是 check（DSH 教训）——null 的乐观尝试必须接受失败可见的代价。

**为什么保留 sidecar 而不是直接报错**：
- InsightaAI 支持多种 provider，不是所有主模型都支持 multimodal。
- 用户可能配置了不支持 multimodal 的主模型（如 DeepSeek）+ 支持的 vision 模型（如 GPT-4o）。
- sidecar fallback 让这类配置也能处理图片，只是信息有损。

## 4. 数据模型

### 4.1 RunStreamAsync 可选参数（v1.1 拍板：不引入 AgentInput）

v1.0 原案（`AgentInput` record + 隐式转换）**推迟到 v2**——v1 只有一种附件维度，为它预付类型 + 隐式转换的抽象成本是 YAGNI；等 v2 出现第二种输入维度时再按真实需求收拢值对象。

**v1.1 拍板（2026-12-07 元培）**：`RunStreamAsync` 加可选参数 `attachments`，置于 `CancellationToken` 之前、保持 ct-last 惯例：

```csharp
public async IAsyncEnumerable<AgentEvent> RunStreamAsync(
    string input,
    AgentContext? context = null,
    IReadOnlyList<string>? attachments = null,
    CancellationToken cancellationToken = default)
```

- 带附件调用：`RunStreamAsync("分析这两张图", context, attachments: paths, cancellationToken: ct)`（attachments/cancellationToken 均须命名传参——位置第 3 参是 attachments，位置传 ct 会编译错误）；无附件调用 `RunStreamAsync("text")` 不受影响
- **迁移成本（v1.2 修正盘点，pi M3）**：位置传 ct 的现有调用点 **4 处**生产代码（ChatApplication.cs:605、RunApplication.cs:319、CliInsightaSubagentAdapter.cs:121、**Agent.cs:894 RunAsync 非流式包装**）+ 少量测试多行调用（AgentArtifactRoundTripTests / AgentLoopContinuationTests / AgentTodoRoundTripTests 等，实施时逐个过），一行改 `cancellationToken:` 命名传参；其余 20+ 调用点零影响
- **为什么不选「attachments 放 ct 后零改动」**：ct 悬在参数列表中间永久违反 C# ct-last 惯例——3 处一行改动换 API 形态长期正确，值得（元培拍板）
- **为什么不重载**：string 重载 + record 重载并存时隐式转换产生解析歧义风险，且扩大 API 面；单签名 + 命名参数最朴素

### 4.2 IAttachmentHandler（扩展接口）

按文件类型路由的处理器抽象。v1 只实现 ImageAttachmentHandler，未来可注册 TextAttachmentHandler、PdfAttachmentHandler 等。

```csharp
namespace InsightaAI.Agent.Vision;

/// <summary>
/// 文件附件处理器：将文件转换为 ContentBlock 注入用户消息。
/// 每种文件类型对应一个 handler，通过 SupportedExtensions 声明支持的扩展名。
/// </summary>
public interface IAttachmentHandler
{
    /// <summary>此 handler 支持的文件扩展名（不含点，小写）。</summary>
    IReadOnlySet<string> SupportedExtensions { get; }

    /// <summary>
    /// 将文件转换为 ContentBlock 列表，加入用户消息。
    /// 返回 null 表示无法处理（如模型不支持、文件损坏等）。
    /// </summary>
    Task<IReadOnlyList<ContentBlock>?> ProcessAsync(
        string source,
        AttachmentContext context,
        CancellationToken ct = default);
}

/// <summary>
/// 附件处理上下文：提供模型能力、配置等信息供 handler 做路由决策。
/// </summary>
public sealed record AttachmentContext
{
    /// <summary>主模型是否声明支持 multimodal。</summary>
    public required bool? PrimaryModelMultimodal { get; init; }

    /// <summary>Sidecar vision 服务（如果配置了 vision 模型）。</summary>
    public IVisionService? VisionService { get; init; }

    /// <summary>图片配置（大小限制、缩放参数等）。</summary>
    public required ImageConfig Config { get; init; }
}
```

### 4.3 ImageAttachmentHandler（v1 唯一实现）

```csharp
namespace InsightaAI.Agent.Vision;

/// <summary>
/// 图片附件处理器。
/// 主模型 multimodal -> ImageBlock inline；非 multimodal -> sidecar fallback。
/// </summary>
public sealed class ImageAttachmentHandler : IAttachmentHandler
{
    public IReadOnlySet<string> SupportedExtensions { get; } = new HashSet<string>
    {
        "png", "jpg", "jpeg", "webp", "gif"
        // v1.2（pi m6）：bmp 移除——三端 inline（Anthropic/OpenAI/Gemini）均不接受 image/bmp，
        // sidecar 时代 bmp 靠宽容的 GLM-4V 类模型可行，inline 时代从「可能可行」变成「三端必 4xx」
    };

    public async Task<IReadOnlyList<ContentBlock>?> ProcessAsync(
        string source, AttachmentContext context, CancellationToken ct = default)
    {
        var (bytes, mediaType) = await _imageLoader.LoadAsync(source, ct);

        // 大小检查——v1.2（pi m4/m5）：不 throw（异常会炸掉 userPrompt 事件），返回错误注记文本；
        // 默认上限对齐最严 inline 提供商（Anthropic 单图 ~5MB base64 前）而非请求级 20MB
        if (bytes.Length > context.Config.MaxSizeBytes)
            return new[] { new TextBlock
            {
                Text = $"[图片 {Path.GetFileName(source)} 大小 {bytes.Length / 1024 / 1024}MB 超过限制 {context.Config.MaxSizeMb}MB，已跳过]"
            } };

        var multimodal = context.PrimaryModelMultimodal;

        if (multimodal == false)
        {
            // sidecar fallback
            if (context.VisionService is null)
                return null; // 触发 VisionUnavailableReason

            // v1.2（pi m2）：现有契约是 AnalyzeAsync(string source, string prompt, ct)。
            // handler 已持有 bytes——二选一，v1 采用 A：接口加 bytes 重载（避免 URL 场景二次下载）：
            //   IVisionService.AnalyzeAsync(byte[] bytes, string mediaType, string prompt, CancellationToken ct)
            // 该接口演进属于 Phase 1 改动面（IVisionService.cs），实施时同步更新 read_image 工具调用点。
            var description = await context.VisionService.AnalyzeAsync(
                bytes, mediaType, "请用中文尽可能详细地描述这张图片。", ct);
            return new[] { new TextBlock { Text = "[图片分析结果]\n" + description } };
        }
        else
        {
            // inline（multimodal == true 或 null）
            // v1 不做缩放，只做大小检查
            return new[] { new ImageBlock
            {
                Source = new ImageSource
                {
                    MediaType = mediaType,
                    Data = Convert.ToBase64String(bytes)
                }
            }};
        }
    }
}
```

### 4.4 RunRequest 扩展

```csharp
public sealed record RunRequest
{
    // ... 现有字段不变 ...

    /// <summary>
    /// 文件附件路径列表（本地路径或 URL）。CLI 负责加载和编码。
    /// Desktop 传文件路径，避免 JSON 请求体过大。
    /// </summary>
    public IReadOnlyList<string>? Attachments { get; init; }
}
```

### 4.5 全局配置

```json
{
  "image": {
    "max_size_mb": 5,
    "max_count": 5
  }
}
```

**v1.2（pi m5）**：默认 20 → 5（对齐最严 inline 提供商 Anthropic 单图 ~5MB base64 前）；`max_dimension` 移除（v1 不缩放，死配置，v2 缩放时再加）。

```csharp
public sealed class ImageConfig
{
    [JsonPropertyName("max_size_mb")]
    public int MaxSizeMb { get; set; } = 5;

    [JsonPropertyName("max_count")]
    public int MaxCount { get; set; } = 5;

    public long MaxSizeBytes => MaxSizeMb * 1024L * 1024L;
}
```
## 5. 落地设计

### 5.1 Agent.RunStreamAsync 改动

当前代码（Agent.cs:686）：

```csharp
var userMessage = Message.FromUser(input);
```

改造后：

```csharp
var userMessage = await BuildUserMessageAsync(input, attachments, cancellationToken);
```

**v1.2 修正（pi M1）**：v1.0 伪代码中 `AttachmentContext.PrimaryModelMultimodal = _cliConfig.DeclaresMultimodal(_modelEntry)` 是跨层引用硬伤——`Agent` 在 core（`InsightaAI.Agent`），`CliConfig`/`ModelEntry` 在 CLI 层，core 不可能持有。修正后的分层：

- **能力值在 AgentFactory 计算并注入**：模型解析完成后，`AgentConfig` 新增 `DeclaresMultimodal: bool?`（CLI 层调用 `CliConfig.DeclaresMultimodal` 填充）；`/model` 热切换重建 Agent 时经同一装配路径刷新
- `IVisionService` 经私有容器 `GetService` 可空解析（与 VisionUnavailableReason 的注册条件对齐）
- `ImageConfig` 经 `AgentCreationOptions`/`AgentConfig` 注入，Agent 不感知 CLI 配置类型

```csharp
private async Task<Message> BuildUserMessageAsync(
    string input, IReadOnlyList<string>? attachments, CancellationToken ct)
{
    // 无附件：保持原行为
    if (attachments is not { Count: > 0 })
        return Message.FromUser(input);

    // v1.2（pi n1）：空文本 + 纯图是 desktop 拖拽主场景——Anthropic 拒绝空 text block，空文本时跳过
    var blocks = new List<ContentBlock>();
    if (!string.IsNullOrEmpty(input))
        blocks.Add(new TextBlock { Text = input });

    var attachmentCtx = new AttachmentContext
    {
        PrimaryModelMultimodal = _config.DeclaresMultimodal,   // AgentFactory 注入（见上）
        VisionService = _visionService,                        // GetService 可空解析
        Config = _imageConfig,
    };

    var processed = 0;
    foreach (var source in attachments)
    {
        var ext = Path.GetExtension(source).TrimStart('.').ToLowerInvariant();
        var handler = _attachmentHandlers.FirstOrDefault(h => h.SupportedExtensions.Contains(ext));

        // v1.2（pi m4）：per-attachment catch——附件处理永不阻断 agentUserPrompt 事件。
        // BuildUserMessageAsync 在首个 yield 前执行，任何 throw 会炸出迭代器：
        // userPrompt 事件不发出、消息不落盘、run 表现为裸 failed——违背「用户消息权威事件」契约。
        // handler 内部的大小检查等同样改为返回错误注记而非 throw。
        try
        {
            if (handler is null)
            {
                blocks.Add(new TextBlock
                {
                    Text = $"[不支持的文件类型: {ext}]，请先转换为图片或文本。"
                });
                continue;
            }

            var result = await handler.ProcessAsync(source, attachmentCtx, ct);
            if (result is null)
            {
                blocks.Add(new TextBlock
                {
                    Text = "[无法处理图片：未配置支持 multimodal 的模型，且无 vision 模型可降级]"
                });
                continue;
            }

            blocks.AddRange(result);
            processed++;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            blocks.Add(new TextBlock
            {
                Text = $"[附件处理失败: {Path.GetFileName(source)} — {ex.Message}]"
            });
        }
    }

    // v1.2（pi m8）：MaxCount 截断语义——超限条目以注记告知（用户知道附了什么但被丢弃），
    // AgentUserPromptEvent.Attachments 始终携带完整请求清单（见 §5.6）
    if (attachments.Count > _imageConfig.MaxCount)
        blocks.Add(new TextBlock
        {
            Text = $"[仅处理前 {_imageConfig.MaxCount} 个附件，其余 {attachments.Count - _imageConfig.MaxCount} 个已忽略]"
        });

    return new Message { Role = MessageRole.User, Content = blocks.ToArray() };
}
```

### 5.2 图片加载复用

从 VisionService 抽取图片加载逻辑为独立组件：

```csharp
/// <summary>
/// 图片加载器：从本地路径或 URL 加载字节和媒体类型。
/// 抽取自 VisionService.LoadImageAsync，供 inline 和 sidecar 两条路径复用。
/// </summary>
public interface IImageLoader
{
    Task<(byte[] Bytes, string MediaType)> LoadAsync(string source, CancellationToken ct = default);
}
```

VisionService 改为依赖 IImageLoader，原有 LoadImageAsync 委托给它。

### 5.3 图片缩放

新增 ImageResizer，在 inline 路径中对超大图片做缩放：

```csharp
/// <summary>
/// 图片缩放工具：超过 maxDimension 时按比例缩小。
/// 参考 Claude Code 的做法：长边缩到 2000px，保持宽高比。
/// </summary>
public static class ImageResizer
{
    public static (byte[] Bytes, string MediaType) ResizeIfNeeded(
        byte[] bytes, string mediaType, int maxDimension)
    {
        // 使用 System.Drawing 或 SixLabors.ImageSharp
    }
}
```

**v1 简化**：不做缩放，只做大小检查（超过 max_size_mb 拒绝）。v2 再加缩放。

**v1.2（pi m5）**：`max_dimension` 在「v1 不缩放」拍板下是死配置——v1 从 `ImageConfig` 移除该字段（§4.3 的配置 JSON 同步删），实施 v2 缩放时再加回；`max_size_mb` 默认值 20 → **5**（对齐最严 inline 提供商 Anthropic 单图 ~5MB base64 前；Gemini inline 请求总载荷 20MB 是请求级而非单图限制）。

### 5.4 Sidecar fallback

当主模型非 multimodal 时，inline 路径降级为 sidecar。与现有 read_image 工具的区别：

| | read_image 工具 | sidecar fallback |
|---|---|---|
| 触发方 | agent 主动调用 | 用户发图时自动触发 |
| prompt | agent 指定 | 固定："请用中文尽可能详细地描述这张图片。" |
| 结果 | ToolResult 返回给 agent | 文本直接拼入用户消息 |
| 上下文 | 独立请求，无对话历史 | 独立请求，无对话历史（相同） |

sidecar fallback 复用 IVisionService.AnalyzeAsync，对每张图片调用一次，结果拼接为文本块加入用户消息。

### 5.5 会话存储

**v1.1 修正**：本节设计的双向转换**已由既有实现覆盖**——`MessageConverters.cs:25`（ImageBlock → ImageContent）与 `:83`（ImageContent → ImageBlock）双向就位，会话 SQLite 化（2026-12-03/04）后 jsonl 契约冻结，转换层健在。Phase 1 的「会话存储转换 1h」工作项**取消**，本节保留作背景。

原设计描述（已实现）：

```csharp
private static ContentItem ToContentItem(ContentBlock block) => block switch
{
    TextBlock tb => new TextContent { Text = tb.Text },
    ImageBlock ib => new ImageContent
    {
        MediaType = ib.Source.MediaType,
        Data = ib.Source.Data  // base64 字符串
    },
    // ...
};
```

**v1 存储策略：存 base64**。

| 方案 | 优点 | 缺点 |
|---|---|---|
| 存 base64 | 简单，resume 直接可用 | 会话文件膨胀（1MB 图片 -> 1.3MB base64） |
| 存文件引用 | 会话文件小 | 需要管理临时文件生命周期，resume 时重新加载 |

v1 选 base64：实现简单，ImageContent.Data 字段已定义为 string，直接存符合现有设计。v2 可加清理逻辑：超过一定大小的图片转为文件引用。

**v1.2 修正（pi m1）**：v1.0 的「URL 来源直接存 URL 不膨胀」**与类型/实现不符，删除**——`ImageSource` 只有 `MediaType`+`Data`（ContentBlocks.cs:61-65，无 Url 字段），三个 adapter 无条件拼 `data:{MediaType};base64,{Data}`，VisionService 对 URL 是急切下载转 base64。URL 附件同样膨胀 jsonl；若真把 URL 存进 `Data` 会产出 `data:image/png;base64,https://...` 垃圾。**v1 一律 base64**；「URL 透传」需 ImageSource 增加 Url 形态 + 三 adapter 改造，列 v2（同时解决 pi m3 的路由问题，见 §5.6）。

### 5.6 CLI 命令

**run 命令**：

```
insighta run --attach screenshot.png --attach diagram.png "分析这两张图"
```

```csharp
[Option("attach")]
public IReadOnlyList<string>? Attachments { get; set; }
```

**chat 命令**：

交互式 chat 中检测用户输入的文件路径：

```
> 看看这张截图 @screenshot.png 有什么问题
```

解析 @path 语法，如果文件存在且扩展名匹配已注册的 handler，加入 attachments 集合（传给 `RunStreamAsync`）。不匹配则忽略，作为普通文本处理。

**v1.2（pi m3）**：`@path` 语法 **v1 仅支持本地路径**——`Path.GetExtension(source)` 对带 query 的 URL 产出垃圾扩展名、无扩展名 URL 完全无法路由（路由判定在 VisionService 内部的 AbsolutePath/Content-Type 兜底**之前**执行），URL 附件统一列入 v2（与 §5.5 的 Url 形态一起做）。

### 5.7 Desktop IPC 协议

Desktop 传文件路径而非 base64：

```json
{
  "input": "分析这张截图",
  "session_id": "...",
  "attachments": ["C:/Users/元培/AppData/Local/Temp/screenshot.png"]
}
```

Desktop UI 侧：
- 消息输入框支持文件选择按钮 / 拖拽图片
- 图片预览缩略图
- 发送时只传路径，CLI 负责加载编码
- 不支持的文件类型：置灰 + 提示

#### 5.7.1 desktop 输入侧现状核查（2026-12-07，实读 Composer / use-composer-send / aware-backend）

desktop 的 Composer **已有相当完整的输入形态骨架**，但与 core 的路径协议之间隔着一次翻译。全输入矩阵：

| 入口 | 现状处理 | 产物 | 落点 |
|---|---|---|---|
| **复制文件 → Ctrl+V** | `handlePaste`（Composer.tsx:304）只拦 `image/*` 剪贴板项；资源管理器复制文件的剪贴板条目 type 为**空串**（CF_HDROP 无 MIME）→ 不命中 → textarea 默认粘贴 | Chromium/Windows 把**文件路径文本**插入正文，按 Enter 作普通文本发送——**无附件语义** | 需增强 |
| 截图 / 复制图片 → Ctrl+V | 拦截 → FileReader 转 base64 → images 草稿（ImageTray 缩略图） | `prompt({ images })`——**base64 通道，天然无磁盘路径** | 需落盘桥接 |
| 拖拽文件 | `onDrop` → `getPathForFile`（preload webUtils 恢复原生路径，Electron sandbox 下 File.path 已移除） | attachments 胶囊 → 发送时**拼成 `@path` 文本**（use-composer-send.ts:197），非结构化字段 | 协议对齐点 |
| + 按钮 / 文件选择器 | `handleFiles` 只收 `image/*` | 图片进 images（base64）；**非图片静默丢弃**（无提示，小瑕疵） | 顺带修 |
| @ 菜单 | 路径胶囊 | 同拖拽，`@path` 文本 | 协议对齐点 |

**两条图片通道的现状**（关键发现）：

1. **images（base64）**——截图/复制图片场景，字节在剪贴板里，**天然没有磁盘路径**；pi 会话真支持（`pi-backend.ts:712` 映射 image block），**insighta 会话被 `aware-backend.ts:270` 显式拒绝**（"Insighta 会话暂不支持图片输入"，fail-fast 占位——比静默丢图好，为本次对接留好了位置）
2. **attachments（路径）**——拖拽/@ 场景，但发送时不是结构化字段而是拼进正文的 `@path` 文本

#### 5.7.2 桥接方案（2026-12-07 元培拍板：协议只留路径形态）

**run 协议（core）只需要支持文件路径；base64 由 desktop 侧先转成文件再发送。** core 协议永远不出现 base64 字段：

```text
截图/复制图片粘贴（剪贴板字节，无路径）
  └─ desktop 侧：base64 → 落盘为文件 → 得到路径
       └─ prompt({ attachments: [路径] })
            └─ run 协议 RunRequest.Attachments（路径列表）
                 └─ core：IImageLoader 读文件 → base64 → ImageBlock inline / sidecar
```

- **落盘位置用会话目录而非全局 temp**——文件跟会话走（sessions delete 一并清理），顺带解决 resume 重放的持久性；落实 ZCode「stages attachment as a real file on disk matters」的业界经验（§1.5）
- **翻译边界在 `aware-backend`**：desktop renderer 的 `prompt({images})`（base64）与 run 协议 `attachments`（路径）的转换在 backend 层完成；core v1 落地后 `aware-backend.ts:270` 的 throw 改为落盘 + 透传
- core 侧设计（§4.x）因该拍板**零改动**

**desktop 侧工作清单（另库，随 core v1 配套）**：

1. `handlePaste` 增强：非 `image/*` 的 files 条目用 `getPathForFile` 解析原生路径 → `appendAttachments`（路径胶囊）——与拖拽完全同构，拖拽的键盘等价物（成本极低，可先行）
2. images 落盘桥接：`aware-backend` 层 base64 → 会话目录文件 → attachments（依赖 core v1 的 run 协议字段）
3. 顺带修：+ 按钮非图片静默丢弃 → 提示
4. 回放渲染（见 §1.4 A2）+ sessions list 摘要附件占位 fallback（pi 自由审查 #4）
5. 回放 choke point 行为确认：`messagesToUIMessages` 对未知 content 类型是跳过还是炸——**core 合入节奏的前置条件**（避免产生桌面端打不开的会话）

### 5.8 Handler 注册

AgentFactory 或 Agent 初始化时注册 handler 链：

```csharp
// v1：只注册图片 handler
var attachmentHandlers = new List<IAttachmentHandler>
{
    new ImageAttachmentHandler(imageLoader)
};

// v2 将添加：
// new TextAttachmentHandler(),
// new PdfAttachmentHandler(),
```

Agent 持有 `IReadOnlyList<IAttachmentHandler>`，BuildUserMessageAsync 中按扩展名匹配。

## 6. 模型能力声明链的复用

现有链路（v1.2 行号修正：AgentFactory.cs ~225-250，原 136-161 已漂移）：

```
vision 模型已配置？
  |- 是 -> 检查 vision 模型 DeclaresMultimodal
  |    |- false -> 警告（不阻断）
  |    `- true/null -> 注册 VisionService
  `- 否 -> 检查主模型 DeclaresMultimodal
       |- false -> 注册 VisionUnavailableReason
       `- true/null -> 不注册（主模型自己处理）
```

新增的 inline 路由复用同一检测：

```text
用户发图片
  |- 主模型 DeclaresMultimodal
  |    |- true  -> inline：ImageBlock 进用户消息
  |    |- null  -> 按 inline 走，失败可见报错（v1.2 修正：不做 mid-turn 降级，见 §3.2）
  |    `- false -> sidecar：VisionService.AnalyzeAsync -> 文本进用户消息
  |              `- vision 模型未配置 -> 报错（VisionUnavailableReason）
```

**关键不变量**：路由决策只依赖 DeclaresMultimodal 的返回值，不引入新的能力声明字段。null（未声明）的处理策略经 v1.2 修正为「乐观尝试 + 失败可见」，避免要求所有模型都显式声明能力，同时不做状态机复杂度不成比例的 mid-turn 降级（§3.2 v1.2 修正四条理由）。

### 6.1 毒性历史边界（v1.2 新增，pi m7 + DSH 业界实证）

inline 图片持久化后，若 `/model` 切到**非多模态模型**再 resume：历史中的 ImageBlock 每轮重放 → provider 400 → Turn failed，直到上下文达 80% 触发 TraditionalCompact 的 StripImages 才自愈（MicroCompact 不动 user 消息）。DSH 社区实证了同一灾难形态（§1.5：「会话无限重试」）。

处置（记档 + 一道防线）：

- 记档为已知边界——用户主动切换模型是低频操作，且可通过再切回多模态模型自愈
- 防线：`/model` 切换目标 `DeclaresMultimodal == false` 且当前会话含图片消息时，给出警告提示（实施于 ChatApplication 的 HandleModelSwitchAsync，随 Phase 1 落地或紧随其后）
- v2 候选：切换时提供「剥离历史图片」选项（StripImages 逻辑复用）
## 7. 安全考量

### 7.1 路径校验

- 本地路径：检查文件存在 + 扩展名在 handler 支持范围内
- **URL：v1 不支持**（pi m3）——路由判定层 `Path.GetExtension` 对 URL 产出垃圾扩展名/无法路由，且 VisionService 内部的协议校验发生在路由判定**之后**；URL 附件与 ImageSource Url 形态一起列 v2
- 已在 VisionService.LoadImageAsync 中实现本地路径校验，IImageLoader 复用即可

### 7.2 大小限制

- 单张图片上限：max_size_mb（**v1.2 默认 20 → 5**，对齐最严 inline 提供商 Anthropic；pi m5），超过以注记跳过（不 throw，见 §4.3）
- 图片数量上限：max_count（默认 5 张），超限条目以注记告知 + 事件携带完整请求清单（§5.1 v1.2 修正）

### 7.3 隐私

- inline 模式：图片 base64 发送给主模型 provider
- sidecar 模式：图片 base64 发送给 vision 模型 provider
- 两种模式都涉及图片外传，与现有 capture_screen 工具的隐私边界一致
- Desktop UI 应在发送图片时提示"图片将发送给 {provider} 处理"

## 8. 实现计划

### Phase 1（v1）：图片 inline + sidecar fallback

**v1.2 更新（2026-12-07 pi review 后）**：迁移盘点修正为 4 处（补 Agent.cs:894）；新增 AgentConfig.DeclaresMultimodal 注入链、IVisionService bytes 重载、handler 注册位置加固（pi Q4）、MessageConverters round-trip 测试；`/model` 毒性历史警告随批或紧随；合计 ~12.5h。

| 改动 | 文件 | 估时 |
|---|---|---|
| `IAttachmentHandler` 接口 + `AttachmentContext` | `Agent/Vision/IAttachmentHandler.cs`（新建） | 0.5h |
| `IImageLoader` 接口 + 从 VisionService 抽取实现 | `Agent/Vision/IImageLoader.cs`（新建） | 1h |
| `ImageAttachmentHandler` 实现（含 IVisionService bytes 重载，pi m2） | `Agent/Vision/ImageAttachmentHandler.cs` + `IVisionService.cs` | 1.5h |
| `RunStreamAsync` 加 `attachments` 可选参数 + **4 处**调用点迁移（§4.1 拍板方案；~~AgentInput record~~ 推迟 v2） | `Agent/Agent.cs:643/:894` + ChatApplication.cs:605 + RunApplication.cs:319 + CliInsightaSubagentAdapter.cs:121 | 1h |
| `AgentConfig.DeclaresMultimodal: bool?` 注入链（pi M1：AgentFactory 算能力、/model 热切换同路径刷新） | `Agent/AgentConfig.cs` + `AgentFactory.cs` | 1h |
| `BuildUserMessageAsync`：附件路由 + per-attachment catch（pi m4）+ inline/sidecar | `Agent/Agent.cs` | 1.5h |
| Handler 注册 + Agent 持有 handler 列表——**只放 AgentFactory 主代理装配分支，不从 Agent 私有容器解析**（pi Q4 加固）；**子代理不装配**（§1.4 A4） | `AgentFactory.cs` | 1h |
| **`AgentUserPromptEvent.Attachments` 字段**（§1.4 A1 已拍板；瞬态语义见 §8.1 m8） | `Agent/Models/AgentEvents.cs` | 0.5h |
| `RunRequest` 加 `Attachments` 字段 | `Run/RunOptions.cs` | 0.5h |
| `RunApplication` 透传 attachments | `Apps/Run/RunApplication.cs` | 0.5h |
| `CliConfig` 加 `ImageConfig` | `Models/CliConfig.cs` | 0.5h |
| ~~会话存储：ImageBlock -> ImageContent 转换~~ | **已实现**（MessageConverters.cs:25/:83，取消） | ~~1h~~ |
| `run` 命令加 `--attach` 参数 | `Commands/RunCommand.cs` | 0.5h |
| `chat` 命令 `@path` 解析 | `Commands/ChatCommand.cs` | 1h |
| 测试：inline + sidecar + 不支持类型 + 事件 Attachments 往返 + **MessageConverters round-trip**（pi n2）+ 毒性历史自愈 | — | 2.5h |
| **合计** | | **~12.5h** |

**desktop 配套（另库，A2）**：回放/LAN 渲染 ImageContent（约 0.5-1 天）+ 输入侧文件选择（§5.7，另估）+ **sessions list 摘要的附件占位 fallback**（pi 自由审查 #4）；建议列 v1 验收项。**节奏警示（pi 自由审查 #5）**：core 先行期间带 ImageContent 的会话在 desktop 回放的行为取决于 `messagesToUIMessages` 对未知 content 类型的处理（跳过还是炸）——**desktop 侧先确认 choke point 行为再定 core 合入节奏**，避免产生桌面端打不开的会话。

### 8.1 pi-coder 交叉 review 处置记录（2026-12-07，v1.2）

**Major（3，全部修入正文）**：

- **M1** §5.1 伪代码跨层引用（core 持有 CliConfig 不可能）→ §5.1 重写：能力值 AgentFactory 计算、`AgentConfig.DeclaresMultimodal: bool?` 注入、/model 热切换同路径刷新
- **M2** §4.1 示例调用与拍板签名自相矛盾（ct 位置传到第 3 参）→ 示例改为 attachments/cancellationToken 均命名传参
- **M3** 迁移盘点漏 `Agent.cs:894`（RunAsync 非流式包装）→ §4.1 盘点修正为 4 处

**Minor（8）**：m1 URL「存 URL 不膨胀」与实现不符 → §5.5 删除，v1 一律 base64，URL 透传列 v2；m2 sidecar 调用签名不匹配 → §4.3 采用接口加 bytes 重载（避免 URL 二次下载）；m3 URL 路由判定层就坏 → §5.6/§7.1 v1 仅本地路径；m4 异常语义未收口 → §5.1 per-attachment catch + 注记化，附件处理永不阻断 userPrompt 事件；m5 max_size_mb=20 超 inline 硬限 → 默认 5MB；max_dimension 死配置 → v1 移除；m6 bmp 三端必 4xx → SupportedExtensions 移除；m7 毒性历史 → §6.1 新增（DSH 实证加持）；m8 事件瞬态语义未写明 → 处置：**事件 Attachments = 瞬态提示（LAN live 渲染），messages.jsonl ImageContent = resume/回放权威形态，路径不落盘**；MaxCount 截断后事件携带完整请求清单（§5.1）

**Nit（6）**：n1 空文本跳过 TextBlock（Anthropic 拒空 text block）→ §5.1；n2 round-trip 测试 → 测试项补；n3 URL 下载零反馈 → 随 URL v2；n4 多图交错占位 → v2；n5 markdown 转义残留 → §4.3 已修；n6 2000 常数 6 处硬编码（TokenEstimatorExtensions ×2 / MicroCompactStrategy ×2 / ContextManager ×2）→ 实施时收常量 + 注释补偏差方向依据（pi Q3：单图高估 25-87%、多图线性无结构性低估，保留不动）

**四问结论**：Q1 支持拍板（评估过塞 AgentContext 的第三形态，YAGNI 否决——per-call 元数据袋不装输入载荷）；Q2 v1 不做 mid-turn 降级（§3.2 已改）；Q3 2000 常数保留（偏差朝高估，安全方向）；Q4 A4 充分——`SubagentInvocationRequest` 无 Attachments 字段，附件到子代理的路径在 v1 契约上**不存在**，AgentFactory 层断言是噪音测试；加固 = handler 注册只放主代理装配分支（Phase 1 表已体现）

### Phase 2（v2，暂不实现）

**文本文件附件**：
- `TextAttachmentHandler`：读取文件内容 -> TextBlock 注入用户消息
- 与 read_file 工具的区别：用户主动附带（语义是"这段内容跟我的问题相关"），agent 不需要再调用工具去读
- 支持：code/config/md/csv/json/log/txt 等

**图片缩放**：
- `ImageResizer.ResizeIfNeeded`：长边缩到 maxDimension（默认 2000px），保持宽高比
- 参考 Claude Code 的做法
- 依赖选择：SixLabors.ImageSharp（跨平台）或 System.Drawing.Common（Windows）

**会话存储优化**：
- 超过一定大小（如 5MB）的图片转为文件引用，复制到会话目录
- resume 时重新加载

### Phase 3（v3，暂不实现）

**PDF 支持**：
- 方案 A：API document block（如果 provider 支持，如 Anthropic 的 `{type: "document"}`）
- 方案 B：文本提取（PdfPig/iTextSharp）-> TextBlock
- 方案 C：页面转图片 -> ImageBlock（保留布局但丢失文本搜索能力）
- Provider 能力检测：扩展 DeclaresMultimodal 或新增 DeclaresDocument 支持

**二进制文档（docx/xlsx）**：
- 文本提取（Open XML SDK 或第三方库）
- 无 API 原生支持，必须转文本

## 9. 关联文档

- [`architecture/permission-policy-design.md`](permission-policy-design.md) — 权限策略设计（FullAccess 无人值守模式下的 AskUserTool 处理）
- [`security/agent-security-design.md`](../security/agent-security-design.md) — SecurityPolicyHook 与 deny_list 设计
- [`architecture/model-management-design.md`](model-management-design.md) — 模型能力声明链与 DeclaresMultimodal
- [`architecture/percho-fork-design.md`](../architecture/percho-fork-design.md) — run 协议与 desktop 对接契约
