using System.Text.Json;
using System.Text.Json.Serialization;

namespace InsightaAI.Agents.Subagents.Invocation;

/// <summary>
/// 属性级枚举 converter attribute：把枚举序列化为 camelCase 字符串。
/// 只在宿主配置属性上显式标注（如 CliConfig.SubagentConfig.Approval 的实际路径
/// CliConfig.Subagent.Approval），不挂枚举本身——全局转换会波及事件流 / Metadata /
/// progress 快照等所有序列化路径。
/// </summary>
public sealed class CamelCaseEnumJsonAttribute : JsonConverterAttribute
{
    public CamelCaseEnumJsonAttribute() : base(typeof(CamelCaseEnumConverterFactory))
    {
    }

    private sealed class CamelCaseEnumConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter? CreateConverter(Type typeToConvert, JsonSerializerOptions options)
            => new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false)
                .CreateConverter(typeToConvert, options);
    }
}
