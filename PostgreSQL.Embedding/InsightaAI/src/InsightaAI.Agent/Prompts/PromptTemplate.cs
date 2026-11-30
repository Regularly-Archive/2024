using System.Reflection;

namespace InsightaAI.Agent.Prompts;

/// <summary>
/// 加载嵌入式提示词模板
/// </summary>
internal static class PromptTemplate
{
    private static readonly Assembly Assembly = typeof(PromptTemplate).Assembly;
    private static readonly string Namespace = typeof(PromptTemplate).Namespace!;

    /// <summary>
    /// 加载嵌入资源中的提示词模板
    /// </summary>
    /// <param name="name">文件名（不含扩展名），如 "incremental-summary"</param>
    /// <returns>模板内容（行尾已规范化为 LF）</returns>
    public static async Task<string> LoadAsync(string name)
    {
        var resourceName = $"{Namespace}.{name}.txt";
        using var stream = Assembly.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        return NormalizeNewlines(await reader.ReadToEndAsync());
    }

    /// <summary>
    /// 同步加载嵌入资源中的提示词模板
    /// </summary>
    public static string Load(string name)
    {
        var resourceName = $"{Namespace}.{name}.txt";
        using var stream = Assembly.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        return NormalizeNewlines(reader.ReadToEnd());
    }

    /// <summary>
    /// 行尾规范化为 LF：模板文件若被编辑器存成 CRLF，CR 会混进渲染结果，与代码内
    /// 显式 \n 拼接的文本混用（TODO #53——根治点在加载层，不依赖每个 .txt 恰好存为 LF）。
    /// </summary>
    public static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>
    /// 加载模板并替换占位符
    /// </summary>
    /// <param name="name">文件名（不含扩展名）</param>
    /// <param name="variables">占位符字典，key 为占位符名称（不含花括号），value 为替换值</param>
    /// <remarks>
    /// 单趟替换：先从模板切出占位符片段，再逐段拼接替换值。这样替换值内部的
    /// <c>{other_key}</c> 字面量不会被后续替换二次解析——todo 清单等替换内容来自模型输出，
    /// 朴素顺序 <c>string.Replace</c> 会让内容里出现其他占位符名时串味（可触发的注入面）。
    /// </remarks>
    public static async Task<string> RenderAsync(string name, Dictionary<string, string>? variables = null)
    {
        var template = await LoadAsync(name);
        return Render(template, variables);
    }

    /// <summary>
    /// 在给定模板文本上做单趟占位符替换（同步核心，供测试直接验证替换语义）。
    /// </summary>
    public static string Render(string template, Dictionary<string, string>? variables)
    {
        if (variables is null || variables.Count == 0)
        {
            return template;
        }

        var builder = new System.Text.StringBuilder(template.Length);
        var cursor = 0;

        while (cursor < template.Length)
        {
            var start = template.IndexOf('{', cursor);
            if (start < 0)
            {
                break;
            }

            // 双花括号形式 {{KEY}}：summary/title 系列模板的历史约定（旧朴素 Replace 靠子串
            // 匹配恰好命中）。解析时视为占位符等价形式，替换后跳过成对的 '}}'。
            var doubleBrace = start + 1 < template.Length && template[start + 1] == '{';
            var openOffset = doubleBrace ? 2 : 1;

            var end = template.IndexOf('}', start + openOffset);
            if (end < 0)
            {
                break;
            }

            var closeOffset = doubleBrace
                && end + 1 < template.Length
                && template[end + 1] == '}'
                    ? 2
                    : 1;

            var key = template.Substring(start + openOffset, end - start - openOffset);
            if (!variables.TryGetValue(key, out var value))
            {
                // 非占位符（或未提供的 key）：保留原样，继续从闭合处之后扫描
                builder.Append(template, cursor, end + closeOffset - cursor);
                cursor = end + closeOffset;
                continue;
            }

            builder.Append(template, cursor, start - cursor);
            // 值同样归一化行尾（pi review M1）：todo 清单等替换内容来自模型输出，可能携带
            // CRLF；只折叠 \r 不触碰花括号，不影响占位符语义。
            builder.Append(NormalizeNewlines(value));
            cursor = end + closeOffset;
        }

        builder.Append(template, cursor, template.Length - cursor);
        return builder.ToString();
    }
}
