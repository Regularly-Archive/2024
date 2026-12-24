using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Globalization;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Tools;
using InsightaAI.Agents.Subagents.Invocation;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Models;

/// <summary>
/// Provider 配置条目（存储在 auth.json 中）
/// </summary>
public class ProviderEntry
{
    /// <summary>
    /// 适配器类型：openai, anthropic, gemini
    /// </summary>
    [JsonPropertyName("adapter")]
    public string Adapter { get; set; } = "openai";

    /// <summary>
    /// API Key
    /// </summary>
    [JsonPropertyName("api_key")]
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// API Base URL（可选）
    /// </summary>
    [JsonPropertyName("base_url")]
    public string? BaseUrl { get; set; }

    /// <summary>
    /// 自定义 HTTP 请求头（可选）
    /// </summary>
    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }
}

/// <summary>
/// Model 配置条目（存储在 models.json 中）
/// </summary>
public class ModelEntry
{
    /// <summary>
    /// 已知的模型能力值。capabilities 是显式声明：未声明（null/空）视为未知，运行时不据此校验。
    /// </summary>
    public static readonly string[] KnownCapabilities = ["multimodal", "reasoning", "tools"];

    /// <summary>
    /// 实际模型 ID（发送给 API 的 model 参数）
    /// </summary>
    [JsonPropertyName("model_id")]
    public string ModelId { get; set; } = "";

    /// <summary>
    /// Provider 标识（运行时由 models.json 键 "{provider}/{model_key}" 解析填充，不落盘）。
    /// 与 ModelId 拼接即用户感知的模型标签，供 token 用量按模型分组；缺省 null 表示来源未确定。
    /// </summary>
    [JsonIgnore]
    public string? ProviderId { get; set; }

    /// <summary>
    /// 模型开关：禁用后不参与运行时选择（primary/secondary/vision 或 run --model 指向它时启动报错）。
    /// 缺省 true，旧 models.json 无此字段时保持可用。
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 能力集声明（如 multimodal/reasoning/tools）。供桌面对接与运行时校验：
    /// 视觉模型显式声明能力且不含 multimodal 时提示降级（主模型不支持多模态但收到图片，可走 read_image 视觉工具处理）。
    /// </summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; set; }

    /// <summary>
    /// 最大输出 token 数（可选）
    /// </summary>
    [JsonPropertyName("max_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTokens { get; set; }

    /// <summary>
    /// 上下文窗口大小（可选，覆盖默认值）
    /// </summary>
    [JsonPropertyName("context_window")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ContextWindow { get; set; }

    /// <summary>
    /// 此部署的推理能力覆盖。配置后完整替代内置目录中同一 adapter/model 的记录，
    /// 适用于兼容网关或自定义模型；未配置时使用内置目录。
    /// </summary>
    [JsonPropertyName("reasoning")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModelReasoningCapability? Reasoning { get; set; }
}

/// <summary>
/// 一个具体模型或部署支持的产品层推理偏好及其原生映射。
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ModelReasoningCapability
{
    /// <summary>
    /// 此模型或部署用于强度控制的唯一原生策略。Off 是独立关闭映射，不属于该策略。
    /// </summary>
    [JsonPropertyName("strategy")]
    public ReasoningStrategy Strategy { get; set; }

    [JsonPropertyName("supported")]
    public HashSet<ReasoningPreference> Supported { get; set; } = [ReasoningPreference.Default];

    [JsonPropertyName("mappings")]
    public Dictionary<ReasoningPreference, ReasoningConfig> Mappings { get; set; } = [];
}

/// <summary>模型能力目录允许的推理强度映射策略。</summary>
public enum ReasoningStrategy
{
    /// <summary>不提供可调强度；模型仍可独立声明 Off 映射。</summary>
    None,

    /// <summary>产品档位映射为供应商原生 effort。</summary>
    Effort,

    /// <summary>产品档位映射为固定 thinking token 预算。</summary>
    Budget
}

/// <summary>工具安全策略配置</summary>
public sealed class SecurityConfig
{
    /// <summary>
    /// 敏感路径 glob 规则（L1，security.sensitive_paths）：命中即拒绝 read_file/write_file/
    /// edit_file/grep/glob 的路径参数。默认内置四条防误操作底线（用户配置整体覆盖，配 [] 可关）。
    /// </summary>
    [JsonPropertyName("sensitive_paths")]
    public List<string> SensitivePaths { get; set; } =
    [
        "**/.env",
        "**/.ssh/**",
        "~/.insighta/config.json",
        "~/.insighta/auth.json"
    ];

    [JsonPropertyName("deny_list")]
    public List<DenyEntry> DenyList { get; set; } = [];

    /// <summary>
    /// 自定义脱敏规则（security.redact_rules）：按值形态打码（不依赖键名），命中值变为
    /// [REDACTED_{name}_{N}]。prefix 模式匹配前缀 + 后续 token 字符；regex 模式直接正则。
    /// </summary>
    [JsonPropertyName("redact_rules")]
    public List<RedactRuleEntry> RedactRules { get; set; } = [];
}

/// <summary>security.redact_rules 条目：name 进占位符类别，pattern/mode 二选一形态。</summary>
public sealed class RedactRuleEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("pattern")]
    public string Pattern { get; set; } = "";

    /// <summary>prefix 或 regex（大小写不敏感解析）。</summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "prefix";
}

/// <summary>
/// 子代理治理配置（subagent-config-design.md）：委派链全局参数统一归置。
/// per-definition 字段（model/tools/capabilities 等）不在此节点，留在各 subagent.json。
/// </summary>
public sealed class SubagentConfig
{
    /// <summary>审批策略：Silent 静态预授权 / Passthrough 经父通道透传审批。config.json 输出 camelCase 字符串。</summary>
    [JsonPropertyName("approval")]
    [CamelCaseEnumJson]
    public SubagentApprovalPolicy Approval { get; set; } = SubagentApprovalPolicy.Silent;

    /// <summary>
    /// 单次 delegate 调用最大路数（1-10）。上限 10 是防请求体失控的护栏，不允许放开。
    /// 注意：单次路数超过并发闸门时超出部分排队等待（SemaphoreSlim 既有语义）。
    /// </summary>
    [JsonPropertyName("max_delegations")]
    public int MaxDelegations { get; set; } = DelegateToolDefaults.MaxDelegations;

    /// <summary>
    /// 并发闸门（1-max_delegations）。默认 4 是实弹验证过的保守值——pi 外部子代理
    /// 是 Node 进程，4 并发曾触发上游滚动限流（2026-11-09 实弹记录）。
    /// </summary>
    [JsonPropertyName("max_concurrency")]
    public int MaxConcurrency { get; set; } = DelegateToolDefaults.DefaultMaxConcurrency;

    /// <summary>子代理 MaxToolRounds 未声明时的 fallback（per-definition 优先）。</summary>
    [JsonPropertyName("default_max_tool_rounds")]
    public int DefaultMaxToolRounds { get; set; } = DelegateToolDefaults.DefaultSubagentMaxToolRounds;

    /// <summary>
    /// 范围校验（写入与读取后统一调用）：违反时抛出，fail fast。
    /// 消息经 <see cref="InvalidSubagentConfigException"/> 携带资源键与参数，
    /// CLI 命令层翻译为当前语言；Load() 等非命令路径用 Exception.Message（英文）兜底。
    /// </summary>
    public void Validate()
    {
        if (MaxDelegations is < 1 or > DelegateToolDefaults.MaxDelegations)
            throw new InvalidSubagentConfigException(
                Localization.CliStrings.ConfigInvalidSubagentRangeFormat,
                "subagent.max_delegations", MaxDelegations.ToString(CultureInfo.InvariantCulture),
                "1", DelegateToolDefaults.MaxDelegations.ToString(CultureInfo.InvariantCulture));
        if (MaxConcurrency < 1 || MaxConcurrency > MaxDelegations)
            throw new InvalidSubagentConfigException(
                Localization.CliStrings.ConfigSubagentConcurrencyAboveDelegationsFormat,
                "subagent.max_concurrency", MaxConcurrency.ToString(CultureInfo.InvariantCulture),
                MaxDelegations.ToString(CultureInfo.InvariantCulture));
        if (DefaultMaxToolRounds < 1)
            throw new InvalidSubagentConfigException(
                Localization.CliStrings.ConfigInvalidPositiveIntFormat,
                "subagent.default_max_tool_rounds", DefaultMaxToolRounds.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// subagent 配置范围校验失败。携带 CliStrings 资源键与格式化参数，供命令层本地化呈现；
/// 直接读 Exception.Message 时为资源键占位替换后的英文默认。
/// </summary>
public sealed class InvalidSubagentConfigException : InvalidOperationException
{
    public string ResourceKey { get; }
    public string[] Args { get; }

    public InvalidSubagentConfigException(string resourceKey, params string[] args)
        : base(string.Format(CultureInfo.InvariantCulture, resourceKey, args))
    {
        ResourceKey = resourceKey;
        Args = args;
    }
}

/// <summary>单条工具拒绝规则配置</summary>
public sealed class DenyEntry
{
    [JsonPropertyName("pattern")]
    public string Pattern { get; set; } = "";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "glob";
}

/// <summary>
/// 认证配置（~/.insighta/auth.json）
/// </summary>
public class AuthConfig
{
    public static readonly string AuthConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".insighta",
        "auth.json");

    /// <summary>
    /// Provider 配置字典，key 为 provider 名称
    /// </summary>
    [JsonPropertyName("providers")]
    public Dictionary<string, ProviderEntry> Providers { get; set; } = [];

    /// <summary>
    /// 加载认证配置
    /// </summary>
    public static AuthConfig Load()
    {
        if (File.Exists(AuthConfigPath))
        {
            var json = File.ReadAllText(AuthConfigPath);
            return System.Text.Json.JsonSerializer.Deserialize<AuthConfig>(json) ?? new AuthConfig();
        }
        return new AuthConfig();
    }

    /// <summary>
    /// 保存认证配置
    /// </summary>
    public void Save()
    {
        var dir = Path.GetDirectoryName(AuthConfigPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            SetDirectoryPermissions(dir);
        }

        var json = System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true
        });
        File.WriteAllText(AuthConfigPath, json);
        SetFilePermissions(AuthConfigPath);
    }

    private static void SetDirectoryPermissions(string dirPath)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var userName = Environment.UserName;
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "icacls",
                    Arguments = $"\"{dirPath}\" /inheritance:r /grant:r \"{userName}:(OI)(CI)F\"",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = System.Diagnostics.Process.Start(psi);
                process?.WaitForExit(5000);
            }
            else
            {
                System.Diagnostics.Process.Start("chmod", "700 " + dirPath)?.WaitForExit(5000);
            }
        }
        catch { }
    }

    private static void SetFilePermissions(string filePath)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var userName = Environment.UserName;
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "icacls",
                    Arguments = $"\"{filePath}\" /inheritance:r /grant:r \"{userName}:F\"",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = System.Diagnostics.Process.Start(psi);
                process?.WaitForExit(5000);
            }
            else
            {
                System.Diagnostics.Process.Start("chmod", "600 " + filePath)?.WaitForExit(5000);
            }
        }
        catch { }
    }
}

/// <summary>
/// CLI 配置（~/.insighta/config.json）
/// </summary>
public class CliConfig
{
    /// <summary>
    /// 配置文件路径（全局偏好与指针；模型列表已拆分至 ModelsPath）
    /// </summary>
    public static readonly string ConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".insighta",
        "config.json");

    /// <summary>
    /// 模型列表文件路径（"provider/model_key" → ModelEntry）
    /// </summary>
    public static readonly string ModelsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".insighta",
        "models.json");

    /// <summary>
    /// 会话存储目录
    /// </summary>
    public static readonly string SessionsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".insighta",
        "sessions");

    /// <summary>
    /// 全局 Skills 目录（兼容主流工具的 .agents/skills 路径）
    /// </summary>
    public static readonly string GlobalSkillsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".agents",
        "skills");

    /// <summary>
    /// 项目级 Skills 目录（当前工作目录下，兼容主流工具的 .agents/skills 路径）
    /// </summary>
    public static readonly string ProjectSkillsDir = Path.Combine(
        Directory.GetCurrentDirectory(),
        ".agents",
        "skills");

    /// <summary>
    /// CLI display language: auto, en-US, or zh-CN.
    /// </summary>
    [JsonPropertyName("language")]
    public string Language { get; set; } = "auto";

    /// <summary>
    /// 模型配置字典，key 为 "provider/model_key" 格式（存储于 models.json，加载时合并进内存模型）
    /// </summary>
    [JsonPropertyName("models")]
    public Dictionary<string, ModelEntry> Models { get; set; } = [];

    /// <summary>
    /// 全局默认模型选择集（新会话的初始参数，copy-on-create 快照进 SessionRecord.model_overrides）。
    /// 三槽位复用 ModelSelectionSet；解析链：run 覆盖 > 会话 model_overrides > 此默认集 > 主模型兜底。
    /// </summary>
    [JsonPropertyName("model_defaults")]
    public InsightaAI.Agent.Models.ModelSelectionSet ModelDefaults { get; set; } = new();

    // ---- 旧键迁移遗留字段（primary_model/secondary_model/vision_model，扁平字符串）----
    // 读取时由 MigrateModelDefaultsIfNeeded 迁入 model_defaults 并清空（保存后不再写出）。
    [JsonPropertyName("primary_model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyPrimaryModel { get; set; }

    [JsonPropertyName("secondary_model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacySecondaryModel { get; set; }

    [JsonPropertyName("vision_model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyVisionModel { get; set; }

    private const string DefaultPrimaryModel = "openai/gpt-4o-mini";

    /// <summary>主模型引用（过渡计算属性，委托 model_defaults.primary.model）</summary>
    [JsonIgnore]
    public string PrimaryModel
    {
        get => ModelDefaults.Primary.Model ?? DefaultPrimaryModel;
        set => ModelDefaults.Primary.Model = value;
    }

    /// <summary>副模型引用（过渡计算属性，委托 model_defaults.secondary.model）</summary>
    [JsonIgnore]
    public string? SecondaryModel
    {
        get => ModelDefaults.Secondary.Model;
        set => ModelDefaults.Secondary.Model = value;
    }

    /// <summary>视觉模型引用（过渡计算属性，委托 model_defaults.vision.model）</summary>
    [JsonIgnore]
    public string? VisionModel
    {
        get => ModelDefaults.Vision.Model;
        set => ModelDefaults.Vision.Model = value;
    }

    /// <summary>
    /// 用户自定义指令（作为动态 System Prompt 的 Layer 3）
    /// </summary>
    [JsonPropertyName("custom_instructions")]
    public string CustomInstructions { get; set; } = "";

    /// <summary>
    /// 最大工具调用轮次
    /// </summary>
    [JsonPropertyName("max_tool_rounds")]
    public int MaxToolRounds { get; set; } = 10;

    /// <summary>
    /// 是否启用内置工具
    /// </summary>
    [JsonPropertyName("enable_builtin_tools")]
    public bool EnableBuiltInTools { get; set; } = true;

    /// <summary>
    /// 环境变量配置
    /// </summary>
    [JsonPropertyName("envs")]
    public Dictionary<string, string> Envs { get; set; } = [];

    /// <summary>工具安全策略</summary>
    [JsonPropertyName("security")]
    public SecurityConfig Security { get; set; } = new();

    [JsonPropertyName("parallel_tool_execution")]
    public bool ParallelToolExecution { get; set; } = true;

    /// <summary>
    /// Stop 判定开关（stop-decision-design.md）：todo 有未完成项时模型想停会被轻推继续。
    /// 用户配置面唯一开关（全局）；策略集合与 Soft/Hard 档位归宿主装配，未装配时无效果。
    /// </summary>
    [JsonPropertyName("enable_stop_check")]
    public bool EnableStopCheck { get; set; } = false;

    /// <summary>
    /// 子代理治理配置（subagent-config-design.md）。与 PermissionPolicy 不同，
    /// 它可以入 config：Silent 是静态预授权基线，任何配置值只会从基线收紧控制，
    /// 不存在静默放宽方向；且它治理的是 Insighta 内部委派，不是宿主任务级授权，
    /// run 协议不携带（2026-11-16 元培拍板）。
    /// </summary>
    [JsonPropertyName("subagent")]
    public SubagentConfig Subagent { get; set; } = new();

    // 权限策略（PermissionPolicy）刻意不入 config：它是「一次会话或任务」的策略，
    // 只经 --permission-policy 显式指定；full_access 的风险自担语义要求每次可见的
    // 显式决策，而非可被遗忘的常驻配置（2026-11-13 元培拍板）。

    /// <summary>
    /// 解析 primary_model，返回 (ProviderName, ModelKey)
    /// </summary>
    public (string ProviderName, string ModelKey) ParsePrimaryModel()
    {
        return ParseModelReference(PrimaryModel);
    }

    /// <summary>
    /// copy-on-create 快照（设计 §6.2）：主模型必填、始终快照（含 thinking）；
    /// 辅助槽位全局未配置不落快照、保持 null = 跟随全局。
    /// run 与 chat 的会话创建共用此规则，避免两处漂移。
    /// </summary>
    public InsightaAI.Agent.Models.ModelSelectionSet BuildInitialModelOverrides(string? primaryKey = null)
    {
        var set = new InsightaAI.Agent.Models.ModelSelectionSet();
        set.Primary.Model = primaryKey ?? PrimaryModel;
        set.Primary.Thinking = ModelDefaults.Primary.Thinking;
        if (!string.IsNullOrWhiteSpace(ModelDefaults.Secondary.Model))
        {
            set.Secondary.Model = ModelDefaults.Secondary.Model;
            set.Secondary.Thinking = ModelDefaults.Secondary.Thinking;
        }
        if (!string.IsNullOrWhiteSpace(ModelDefaults.Vision.Model))
        {
            set.Vision.Model = ModelDefaults.Vision.Model;
            set.Vision.Thinking = ModelDefaults.Vision.Thinking;
        }
        return set;
    }

    /// <summary>
    /// 解析 model 引用，返回 (ProviderName, ModelKey)
    /// </summary>
    public static (string ProviderName, string ModelKey) ParseModelReference(string modelRef)
    {
        var parts = modelRef.Split('/', 2);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            throw new InvalidOperationException(
                $"Invalid model reference: '{modelRef}'. Expected format: 'provider/model_key'.");
        return (parts[0], parts[1]);
    }

    /// <summary>
    /// 会话快照 model 列 → 模型引用 key（provider/model）。
    /// 统一约定（2026-12-25 元培拍板，与 run 对齐）：sessions.model 存裸 modelId、provider 分列，
    /// 读取时按 provider/model 拼接；存量 chat 会话（统一前写入）的 model 列已是完整引用，
    /// 判 Contains('/') 后原样使用——读取宽容消化存量，不做数据迁移。
    /// 启发式前提不变量：ModelKey 本身不含 '/'（当前 models.json 约定，见 design §6.5）——
    /// 含 '/' 的裸 id（如 openrouter 的 anthropic/claude 形态）会被误判为 legacy 完整引用。
    /// </summary>
    public static string ToModelReference(string sessionModel, string sessionProvider) =>
        sessionModel.Contains('/')
            ? sessionModel
            : $"{sessionProvider}/{sessionModel}";

    /// <summary>
    /// 模型引用 key → 裸 modelId（剥 provider 前缀）。裸 modelId（无 '/'）原样返回，
    /// 故对统一前后的 sessions.model 均安全；注意 ParseModelReference 对裸 id 会抛异常，不适用此处。
    /// 语义与 ParseModelReference 对齐（Split('/', 2)：第一个 '/' 前是 provider、其余归 ModelKey），
    /// 因此剥的是第一个 '/' 前的前缀（LastIndexOf 会把含 '/' 的 ModelKey 错误剥到最后段）。
    /// </summary>
    public static string StripProviderPrefix(string modelRef) =>
        modelRef[(modelRef.IndexOf('/') + 1)..];

    /// <summary>
    /// 获取指定 provider 的 ProviderEntry
    /// </summary>
    public ProviderEntry GetProvider(AuthConfig auth, string providerName)
    {
        if (!auth.Providers.TryGetValue(providerName, out var provider))
            throw new InvalidOperationException(
                $"Provider '{providerName}' not found in auth config. Run 'config' to add it.");
        return provider;
    }

    /// <summary>
    /// 获取指定 model 引用的 ModelEntry
    /// </summary>
    public ModelEntry GetModel(string modelRef)
    {
        if (!Models.TryGetValue(modelRef, out var model))
            throw new InvalidOperationException(
                $"Model '{modelRef}' not found in models.json. Run 'config' to add it.");
        return model;
    }

    /// <summary>
    /// 校验一个模型引用可安全用于运行时选择（存在、已启用、供应商已配置）。
    /// 任一不满足时抛出带来源说明的异常；返回 (providerKey, entry) 供调用方继续装配。
    /// </summary>
    public (string ProviderKey, ModelEntry Model) EnsureModelUsable(
        AuthConfig auth, string? modelRef, string source)
    {
        if (string.IsNullOrWhiteSpace(modelRef))
            throw new InvalidOperationException($"{source} model is not configured.");
        if (!Models.TryGetValue(modelRef, out var model))
            throw new InvalidOperationException(
                $"Model '{modelRef}' (source: {source}) is not configured in models.json. Run 'config' to add it.");
        if (!model.Enabled)
            throw new InvalidOperationException(
                $"Model '{modelRef}' (source: {source}) is disabled. Enable it in models.json or pick another model.");
        var providerKey = modelRef[..modelRef.IndexOf('/')];
        if (!auth.Providers.ContainsKey(providerKey))
            throw new InvalidOperationException(
                $"Provider '{providerKey}' for model '{modelRef}' (source: {source}) is not configured in auth.json.");
        return (providerKey, model);
    }

    /// <summary>
    /// 声明了 capabilities 且不含 multimodal 时返回 false（可用于视觉模型提示与图片降级判断）；
    /// 未声明视为未知，返回 null。
    /// </summary>
    public static bool? DeclaresMultimodal(ModelEntry model) =>
        model.Capabilities is not { Count: > 0 }
            ? null
            : model.Capabilities.Contains("multimodal", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 解析 primary_model，返回 (ProviderEntry, ModelEntry)
    /// </summary>
    public (ProviderEntry Provider, ModelEntry Model) ResolvePrimaryModel(AuthConfig auth)
    {
        var (providerName, _) = ParsePrimaryModel();
        var provider = GetProvider(auth, providerName);
        var model = GetModel(PrimaryModel);
        return (provider, model);
    }

    /// <summary>
    /// 加载配置（config.json 全局偏好 + models.json 模型列表，合并为单一内存模型）
    /// </summary>
    public static CliConfig Load() => LoadFrom(ConfigPath, ModelsPath);

    /// <summary>
    /// 从指定位置加载（含一次性自动迁移：config.json 内嵌的 models 段搬移至 models.json）
    /// </summary>
    public static CliConfig LoadFrom(string configPath, string modelsPath)
    {
        var config = new CliConfig();
        if (File.Exists(configPath))
        {
            var json = File.ReadAllText(configPath);
            try
            {
                config = JsonSerializer.Deserialize<CliConfig>(json, CreateJsonOptions()) ?? new CliConfig();
            }
            catch (JsonException exception)
            {
                throw new InvalidOperationException(
                    $"Invalid config file '{configPath}' at '{exception.Path}'. " +
                    "Check the JSON syntax and documented reasoning capability field names.",
                    exception);
            }
        }

        MigrateModelsIfNeeded(config, configPath, modelsPath);
        MigrateModelDefaultsIfNeeded(config, configPath);
        // 手改 config 可能把 "subagent": null 写进来——置回默认而非抛裸 NRE
        config.Subagent ??= new SubagentConfig();
        // fail fast：范围外的委派参数会在运行时以更隐蔽的方式出错（限流/进程失控），
        // 加载期直接拒绝并指向具体键（subagent-config-design.md §3）。
        try
        {
            config.Subagent.Validate();
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException($"Invalid config file '{configPath}': {exception.Message}", exception);
        }

        if (File.Exists(modelsPath))
        {
            var modelsJson = File.ReadAllText(modelsPath);
            var models = JsonSerializer.Deserialize<Dictionary<string, ModelEntry>>(modelsJson, CreateJsonOptions());
            if (models != null)
            {
                // 模型标签的 provider 部分来自 models.json 键（唯一权威）：两个厂商提供同一
                // model_id 时各自 key 不同，绝不按 ModelId 反查（会张冠李戴）。
                // 畸形 key（空段如 "p/"、"/m"）只跳过填充，不让整个 config 加载硬失败——
                // 手改 models.json 一个坏 key 不应导致 CLI 全体不可用（§7.1）。
                foreach (var (modelRef, entry) in models)
                {
                    if (!modelRef.Contains('/'))
                        continue;
                    try
                    {
                        entry.ProviderId = ParseModelReference(modelRef).ProviderName;
                    }
                    catch (InvalidOperationException)
                    {
                        entry.ProviderId = null;
                    }
                }
                config.Models = models;
            }
        }

        return config;
    }

    /// <summary>
    /// 一次性迁移：config.json 仍带 models 段且 models.json 尚不存在时，搬移后重写 config.json。
    /// 先写 models.json 再重写 config.json，中途失败不会丢数据。
    /// </summary>
    private static void MigrateModelsIfNeeded(CliConfig config, string configPath, string modelsPath)
    {
        if (config.Models.Count == 0 || File.Exists(modelsPath))
        {
            return;
        }

        WriteModelsFile(modelsPath, config.Models);

        var json = JsonSerializer.SerializeToNode(config, CreateJsonOptions()) as JsonObject;
        json?.Remove("models");
        File.WriteAllText(configPath, json?.ToString() ?? string.Empty);
    }

    /// <summary>
    /// 一次性迁移：config.json 仍带扁平 primary_model/secondary_model/vision_model 键时，
    /// 迁入 model_defaults 对应槽位（新结构已设值优先）并重写 config.json 清掉旧键。
    /// </summary>
    private static void MigrateModelDefaultsIfNeeded(CliConfig config, string configPath)
    {
        var legacyPrimary = config.LegacyPrimaryModel;
        var legacySecondary = config.LegacySecondaryModel;
        var legacyVision = config.LegacyVisionModel;
        if (legacyPrimary is null && legacySecondary is null && legacyVision is null)
        {
            return;
        }

        if (config.ModelDefaults.Primary.Model is null && legacyPrimary is not null)
            config.ModelDefaults.Primary.Model = legacyPrimary;
        if (config.ModelDefaults.Secondary.Model is null && legacySecondary is not null)
            config.ModelDefaults.Secondary.Model = legacySecondary;
        if (config.ModelDefaults.Vision.Model is null && legacyVision is not null)
            config.ModelDefaults.Vision.Model = legacyVision;

        config.LegacyPrimaryModel = null;
        config.LegacySecondaryModel = null;
        config.LegacyVisionModel = null;

        var json = JsonSerializer.SerializeToNode(config, CreateJsonOptions()) as JsonObject;
        json?.Remove("models");
        json?.Remove("primary_model");
        json?.Remove("secondary_model");
        json?.Remove("vision_model");
        File.WriteAllText(configPath, json?.ToString() ?? string.Empty);
    }

    /// <summary>
    /// 保存配置：全局偏好写 config.json（不含 models），模型列表写 models.json
    /// </summary>
    public void Save() => SaveTo(ConfigPath, ModelsPath);

    /// <summary>
    /// 保存到指定位置（config.json 与 models.json 分别整文件覆盖写入；非原子写，
    /// 两次写盘之间失败会留下不一致对）
    /// </summary>
    public void SaveTo(string configPath, string modelsPath)
    {
        foreach (var path in new[] { configPath, modelsPath })
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        var node = JsonSerializer.SerializeToNode(this, CreateJsonOptions()) as JsonObject;
        node?.Remove("models");
        File.WriteAllText(configPath, node?.ToString() ?? string.Empty);

        WriteModelsFile(modelsPath, Models);
    }

    private static void WriteModelsFile(string modelsPath, Dictionary<string, ModelEntry> models)
    {
        File.WriteAllText(modelsPath, JsonSerializer.Serialize(models, CreateJsonOptions()));
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    /// <summary>
    /// 确保会话目录存在
    /// </summary>
    public static void EnsureSessionsDir()
    {
        if (!Directory.Exists(SessionsDir))
        {
            Directory.CreateDirectory(SessionsDir);
        }
    }
}
