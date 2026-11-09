using InsightaAI.Agent.Cli.Services;

namespace InsightaAI.Agents.Subagents.Tests.Services;

public sealed class PiJsonEventReaderTests
{
    [Fact]
    public void TryParse_AssistantMessageEnd_ExtractsRoleAndText()
    {
        const string line = """
        {"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"hello "},{"type":"text","text":"from pi"}]}}
        """;

        var evt = PiJsonEventReader.TryParse(line);

        Assert.NotNull(evt);
        Assert.Equal("message_end", evt.Type);
        Assert.Equal("assistant", evt.MessageRole);
        Assert.Equal("hello from pi", evt.Text);
    }

    [Fact]
    public void TryParse_UserMessageEnd_ExtractsRole()
    {
        const string line = """
        {"type":"message_end","message":{"role":"user","content":[{"type":"text","text":"prompt"}]}}
        """;

        var evt = PiJsonEventReader.TryParse(line);

        Assert.NotNull(evt);
        Assert.Equal("message_end", evt.Type);
        Assert.Equal("user", evt.MessageRole);
    }

    [Fact]
    public void TryParse_ToolExecutionStart_ExtractsToolName()
    {
        const string line = """
        {"type":"tool_execution_start","toolCallId":"call-1","toolName":"bash","args":{"command":"ls"}}
        """;

        var evt = PiJsonEventReader.TryParse(line);

        Assert.NotNull(evt);
        Assert.Equal("tool_execution_start", evt.Type);
        Assert.Equal("bash", evt.ToolName);
        Assert.Null(evt.ToolIsError);
    }

    [Fact]
    public void TryParse_ToolExecutionEnd_ExtractsErrorFlag()
    {
        const string line = """
        {"type":"tool_execution_end","toolCallId":"call-1","toolName":"bash","result":"ok","isError":false}
        """;

        var evt = PiJsonEventReader.TryParse(line);

        Assert.NotNull(evt);
        Assert.Equal("tool_execution_end", evt.Type);
        Assert.False(evt.ToolIsError);
    }

    [Fact]
    public void TryParse_UnconsumedEvent_StillReturnsType()
    {
        const string line = """{"type":"agent_start"}""";

        var evt = PiJsonEventReader.TryParse(line);

        Assert.NotNull(evt);
        Assert.Equal("agent_start", evt.Type);
        Assert.Null(evt.MessageRole);
        Assert.Null(evt.ToolName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{ not valid json }")]
    [InlineData("""{"noType": 1}""")]
    public void TryParse_MalformedLine_ReturnsNull(string line)
    {
        Assert.Null(PiJsonEventReader.TryParse(line));
    }

    [Fact]
    public void TryParse_LineSeparatorInsideJsonString_StaysWithinTheLine()
    {
        // U+2028/U+2029 are valid inside JSON strings but are treated as line breaks by generic
        // line readers; a correct LF-only reader keeps this line intact and parseable.
        const string line = """{"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"before\u2028after"}]}}""";

        var evt = PiJsonEventReader.TryParse(line);

        Assert.NotNull(evt);
        Assert.Contains("before\u2028after", evt.Text);
    }
}
