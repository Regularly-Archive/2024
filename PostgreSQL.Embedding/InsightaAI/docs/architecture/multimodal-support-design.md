# 多模态支持设计：图片内联与自适应路由

- 状态：**草案**
- 日期：2026-10-28
- 范围：`InsightaAI.Agent`（Agent / VisionService）、`InsightaAI.Agent.Cli`（RunApplication / AgentFactory / RunOptions / CliConfig）、`InsightaAI.LLM`（Message / ContentBlocks）、桌面对接契约
- 决策来源：2026-10-28 与元培讨论——利用已有模型能力声明链做 inline/sidecar 自适应路由，附件接口按类型路由，v1 限定图片

## 1. 背景

### 1.1 现状：Sidecar 模式

图片处理走独立链路，不进入主对话：

```
用户提到图片路径 -> read_image 工具 -> VisionService 独立调用视觉模型 -> 返回文本描述 -> 文本进入主对话
```

VisionService.cs:8 注释明确：
> 图像不进入主对话，主模型无需多模态能力。

已有基础设施：

| 组件 | 位置 | 状态 |
|---|---|---|
| `ImageBlock` / `ImageSource` | `LLM/Models/ContentBlocks.cs:51-64` | 已定义，base64 + media_type |
| `ImageContent` | `Agent/Storage/StorageModels.cs:136-143` | 已定义，存储层支持 |
| `ModelSelectionSet.Vision` | `Agent/Models/ModelSelectionSet.cs` | vision 槽位 |
| `DeclaresMultimodal(ModelEntry)` | `CliConfig.cs:469-472` | 返回 bool?（true/false/null） |
| `VisionService.LoadImageAsync` | `Vision/VisionService.cs:85-116` | 本地路径 + URL 加载、base64 编码 |
| `Agent.RunStreamAsync(string input)` | `Agent/Agent.cs:626` | 只接收 string，不支持附件 |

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
  |- 图片 (png/jpg/jpeg/webp/gif/bmp)
  |    |- 主模型 DeclaresMultimodal == true -> ImageBlock 直接进用户消息（inline）
  |    |- 主模型 DeclaresMultimodal == null -> 尝试 inline，API 报错时降级 sidecar
  |    `- 主模型 DeclaresMultimodal == false -> VisionService sidecar -> 文本进用户消息
  |- 文本文件 (v2)
  |    -> 读取内容 -> TextBlock 进用户消息
  |- PDF (v3)
  |    -> API document block 或文本提取
  `- 不支持的类型 -> 拒绝 + 提示
```

### 3.2 图片自适应路由

```
用户发图片
  |- 主模型 DeclaresMultimodal == true  -> 图片作为 ImageBlock 直接进用户消息（inline）
  |- 主模型 DeclaresMultimodal == null  -> 默认尝试 inline，API 报错时降级 sidecar
  |- 主模型 DeclaresMultimodal == false，配置了 vision 模型 -> 走现有 VisionService sidecar
  `- 主模型非 multimodal，无 vision 模型 -> 报错（现有 VisionUnavailableReason 机制）
```

**设计原则**：
- inline 是首选路径——图片直接进主对话，信息无损。
- sidecar 是 fallback——主模型不支持 multimodal 时，用 vision 模型转文本。
- 路由决策点在 Agent.RunStreamAsync 入口处，不在工具层。

**为什么保留 sidecar 而不是直接报错**：
- InsightaAI 支持多种 provider，不是所有主模型都支持 multimodal。
- 用户可能配置了不支持 multimodal 的主模型（如 DeepSeek）+ 支持的 vision 模型（如 GPT-4o）。
- sidecar fallback 让这类配置也能处理图片，只是信息有损。

## 4. 数据模型

### 4.1 AgentInput（新增）

Agent.RunStreamAsync 当前签名只接收 string input。改为接收一个包含文本和附件的结构：

```csharp
namespace InsightaAI.Agent;

/// <summary>
/// Agent 输入：文本 + 可选文件附件。
/// </summary>
public sealed record AgentInput
{
    public required string Text { get; init; }

    /// <summary>
    /// 文件附件路径列表（本地路径或 http(s) URL）。
    /// Agent 根据文件类型路由到对应的 IAttachmentHandler。
    /// v1 只支持图片类型；未来扩展文本文件、PDF 等。
    /// </summary>
    public IReadOnlyList<string>? Attachments { get; init; }

    /// <summary>纯文本输入的隐式转换，保持现有调用兼容。</summary>
    public static implicit operator AgentInput(string text) => new() { Text = text };
}
```

Agent.RunStreamAsync 签名改为：

```csharp
public async IAsyncEnumerable<AgentEvent> RunStreamAsync(
    AgentInput input,
    AgentContext? context = null,
    [EnumeratorCancellation] CancellationToken cancellationToken = default)
```

现有调用 agent.RunStreamAsync(request.Input, context, ct) 因为隐式转换，无需改动。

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
        "png", "jpg", "jpeg", "webp", "gif", "bmp"
    };

    public async Task<IReadOnlyList<ContentBlock>?> ProcessAsync(
        string source, AttachmentContext context, CancellationToken ct = default)
    {
        var (bytes, mediaType) = await _imageLoader.LoadAsync(source, ct);

        // 大小检查
        if (bytes.Length > context.Config.MaxSizeBytes)
            throw new InvalidOperationException(
                $"图片大小 {bytes.Length / 1024 / 1024}MB 超过限制 {context.Config.MaxSizeMb}MB");

        var multimodal = context.PrimaryModelMultimodal;

        if (multimodal == false)
        {
            // sidecar fallback
            if (context.VisionService is null)
                return null; // 触发 VisionUnavailableReason

            var description = await context.VisionService.AnalyzeAsync(
                bytes, mediaType, "请用中文尽可能详细地描述这张图片。", ct);
            return new[] { new TextBlock { Text = $"[图片分析结果]\\n{description}" } };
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
    "max_size_mb": 20,
    "max_dimension": 2000,
    "max_count": 5
  }
}
```

```csharp
public sealed class ImageConfig
{
    [JsonPropertyName("max_size_mb")]
    public int MaxSizeMb { get; set; } = 20;

    [JsonPropertyName("max_dimension")]
    public int MaxDimension { get; set; } = 2000;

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
var userMessage = await BuildUserMessageAsync(input, cancellationToken);
```

```csharp
private async Task<Message> BuildUserMessageAsync(AgentInput input, CancellationToken ct)
{
    // 无附件：保持原行为
    if (input.Attachments is not { Count: > 0 })
        return Message.FromUser(input.Text);

    // 有附件：按类型路由到 handler
    var blocks = new List<ContentBlock> { new TextBlock { Text = input.Text } };

    foreach (var source in input.Attachments.Take(_imageConfig.MaxCount))
    {
        var ext = Path.GetExtension(source).TrimStart('.').ToLowerInvariant();
        var handler = _attachmentHandlers.FirstOrDefault(h => h.SupportedExtensions.Contains(ext));

        if (handler is null)
        {
            blocks.Add(new TextBlock
            {
                Text = $"[不支持的文件类型: {ext}]，请先转换为图片或文本。"
            });
            continue;
        }

        var attachmentCtx = new AttachmentContext
        {
            PrimaryModelMultimodal = _cliConfig.DeclaresMultimodal(_modelEntry),
            VisionService = _visionService,
            Config = _imageConfig,
        };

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
    }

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

存储层已支持 ImageContent（StorageModels.cs:136-143）。Message.ToMessageRecord() 需要处理 ImageBlock 到 ImageContent 的转换：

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

v1 选 base64：实现简单，ImageContent.Data 字段已定义为 string，直接存符合现有设计。如果图片来源是 URL，直接存 URL 而非 base64，不膨胀。v2 可加清理逻辑：超过一定大小的图片转为文件引用。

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

解析 @path 语法，如果文件存在且扩展名匹配已注册的 handler，加入 AgentInput.Attachments。不匹配则忽略，作为普通文本处理。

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

现有链路（AgentFactory.cs:136-161）：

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

```
用户发图片
  |- 主模型 DeclaresMultimodal
  |    |- true  -> inline：ImageBlock 进用户消息
  |    |- null  -> 尝试 inline，API 报错时降级 sidecar（如果 vision 模型已配置）
  |    `- false -> sidecar：VisionService.AnalyzeAsync -> 文本进用户消息
  |              `- vision 模型未配置 -> 报错（VisionUnavailableReason）
```

**关键不变量**：路由决策只依赖 DeclaresMultimodal 的返回值，不引入新的能力声明字段。null（未声明）的处理策略是"乐观尝试 + 降级"，避免要求所有模型都显式声明能力。
## 7. 安全考量

### 7.1 路径校验

- 本地路径：检查文件存在 + 扩展名在 handler 支持范围内
- URL：只允许 http/https，禁止 file:// 和其他协议
- 已在 VisionService.LoadImageAsync 中实现，IImageLoader 复用即可

### 7.2 大小限制

- 单张图片上限：max_size_mb（默认 20MB），超过拒绝
- 图片数量上限：max_count（默认 5 张），超过截断 + 提示
- 已在 VisionService.EnsureSize 中实现单张检查，数量检查在 BuildUserMessageAsync 中新增

### 7.3 隐私

- inline 模式：图片 base64 发送给主模型 provider
- sidecar 模式：图片 base64 发送给 vision 模型 provider
- 两种模式都涉及图片外传，与现有 capture_screen 工具的隐私边界一致
- Desktop UI 应在发送图片时提示"图片将发送给 {provider} 处理"

## 8. 实现计划

### Phase 1（v1）：图片 inline + sidecar fallback

| 改动 | 文件 | 估时 |
|---|---|---|
| `AgentInput` record + 隐式转换 | `Agent/AgentInput.cs`（新建） | 0.5h |
| `IAttachmentHandler` 接口 + `AttachmentContext` | `Agent/Vision/IAttachmentHandler.cs`（新建） | 0.5h |
| `IImageLoader` 接口 + 从 VisionService 抽取实现 | `Agent/Vision/IImageLoader.cs`（新建） | 1h |
| `ImageAttachmentHandler` 实现 | `Agent/Vision/ImageAttachmentHandler.cs`（新建） | 1.5h |
| `Agent.RunStreamAsync` 签名改为 `AgentInput` | `Agent/Agent.cs` | 1h |
| `BuildUserMessageAsync`：附件路由 + inline/sidecar | `Agent/Agent.cs` | 1.5h |
| Handler 注册 + Agent 持有 handler 列表 | `Agent/Agent.cs` + `AgentFactory.cs` | 1h |
| `RunRequest` 加 `Attachments` 字段 | `Run/RunOptions.cs` | 0.5h |
| `RunApplication` 构造 AgentInput 透传 | `Apps/Run/RunApplication.cs` | 0.5h |
| `CliConfig` 加 `ImageConfig` | `Models/CliConfig.cs` | 0.5h |
| 会话存储：ImageBlock -> ImageContent 转换 | `Agent/Storage/` 或 MessageExtensions | 1h |
| `run` 命令加 `--attach` 参数 | `Commands/RunCommand.cs` | 0.5h |
| `chat` 命令 `@path` 解析 | `Commands/ChatCommand.cs` | 1h |
| 测试：inline + sidecar + 不支持类型 | — | 2h |
| **合计** | | **~13h** |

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
