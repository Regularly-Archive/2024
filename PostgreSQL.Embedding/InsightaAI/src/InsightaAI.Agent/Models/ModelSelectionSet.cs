using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Models;

/// <summary>
/// thinking 档位统一 camelCase 字符串（如 "balance"）。
/// 直接用无参 <see cref="JsonStringEnumConverter{ReasoningPreference}"/> 会输出 PascalCase（成员原名），
/// 与 config.json / run 事件流的 camelCase 约定不一致（attribute 优先级高于 options 级 converter）。
/// </summary>
public sealed class CamelCaseReasoningPreferenceConverter
    : JsonStringEnumConverter<ReasoningPreference>
{
    public CamelCaseReasoningPreferenceConverter() : base(JsonNamingPolicy.CamelCase) { }
}

/// <summary>
/// 一个模型槽位的选择（primary / secondary / vision 复用同一结构）。
/// model 为 null = 该槽位未选择（全局层表示未配置，会话层表示跟随全局）；
/// thinking 为 null = 模型默认（default 档，不发送控制字段）。
/// </summary>
public class ModelSelection
{
    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    [JsonPropertyName("thinking")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(CamelCaseReasoningPreferenceConverter))]
    public ReasoningPreference? Thinking { get; set; }
}

/// <summary>
/// 三槽位模型选择集。同一类型在两处实例化，语义对称：
/// - config.json 的 model_defaults：全局默认选择集（新会话的初始参数）；
/// - SessionRecord 的 model_overrides：会话选择集（相对全局的会话级值，槽位无值 = 跟随全局）。
/// 设计见 docs/architecture/model-management-design.md §3.2。
/// </summary>
public class ModelSelectionSet
{
    [JsonPropertyName("primary")]
    public ModelSelection Primary { get; set; } = new();

    [JsonPropertyName("secondary")]
    public ModelSelection Secondary { get; set; } = new();

    [JsonPropertyName("vision")]
    public ModelSelection Vision { get; set; } = new();

    /// <summary>按槽位名取选择（primary/secondary/vision），未知槽位抛异常</summary>
    public ModelSelection GetSlot(string slot) => slot switch
    {
        "primary" => Primary,
        "secondary" => Secondary,
        "vision" => Vision,
        _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, "Unknown model slot.")
    };
}
