using InsightaAI.Agent.Prompts;
using Xunit;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// PromptTemplate 行尾规范化（TODO #53 模板化迁移）：
/// 模板 .txt 被编辑器存成 CRLF 时，加载层统一归一为 LF，渲染结果不再混入 CR——
/// 不再依赖每个模板文件恰好保存为 LF（根治点在加载层而非单个代码点）。
/// </summary>
public class PromptTemplateTests
{
    [Fact]
    public void NormalizeNewlines_CrlfToLf()
    {
        var normalized = PromptTemplate.NormalizeNewlines("a\r\nb\r\nc");
        Assert.Equal("a\nb\nc", normalized);
    }

    [Fact]
    public void NormalizeNewlines_LfOnly_Unchanged()
    {
        var normalized = PromptTemplate.NormalizeNewlines("a\nb\nc");
        Assert.Equal("a\nb\nc", normalized);
    }

    [Fact]
    public void Render_ValueCarryingCrlf_IsNormalized()
    {
        // pi review M1：替换值（如模型 write_todo 写入的清单内容）可能携带 CRLF，
        // 渲染时与模板文本同规则归一化，防 #53 症状经数据路径复发。
        var rendered = PromptTemplate.Render(
            "line:\n{items}\nend",
            new Dictionary<string, string> { ["items"] = "a\r\nb" });
        Assert.Equal("line:\na\nb\nend", rendered);
        Assert.DoesNotContain("\r", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_StopNudgeTemplate_LfOnlyWithPlaceholders()
    {
        // 走真实嵌入资源加载路径：无论 stop-nudge.txt 以什么行尾保存，产出恒为 LF
        var template = await PromptTemplate.LoadAsync("stop-nudge");
        Assert.DoesNotContain("\r", template, StringComparison.Ordinal);
        Assert.Contains("{unfinished_count}", template, StringComparison.Ordinal);
        Assert.Contains("{todo_list}", template, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_StopFallbackTemplate_LfOnly()
    {
        var template = await PromptTemplate.LoadAsync("stop-fallback");
        Assert.DoesNotContain("\r", template, StringComparison.Ordinal);
    }
}
