using System.Text.Json;
using InsightaAI.Agent.Cli.Services.Inbox;

namespace InsightaAI.Agent.Cli.Tests.Services.Inbox;

public class InboxHandoffDetailTests
{
    private static readonly InboxHandoffDetail Sample = new()
    {
        EnvelopeId = "01MB01MDMNEQRERRE5NBRW8B5N",
        FromId = "89e210e979e2",
        FromTitle = "打招呼",
        Summary = "--from 拍板保留已落档三处",
    };

    [Fact]
    public void TryFrom_StronglyTypedInstance_PassesThrough()
    {
        var result = InboxHandoffDetail.TryFrom(Sample);

        Assert.NotNull(result);
        Assert.Equal(Sample.EnvelopeId, result.EnvelopeId);
        Assert.Equal(Sample.FromTitle, result.FromTitle);
    }

    [Fact]
    public void TryFrom_JsonElement_AfterHistoryRoundTrip_Parses()
    {
        // MessageRecord.Details round-trips through messages.jsonl as JsonElement because the
        // model declares object? - the renderer must handle this shape, not just the typed one.
        var element = JsonSerializer.SerializeToElement(Sample);

        var result = InboxHandoffDetail.TryFrom(element);

        Assert.NotNull(result);
        Assert.Equal(Sample.EnvelopeId, result.EnvelopeId);
        Assert.Equal(Sample.FromId, result.FromId);
        Assert.Equal(Sample.Summary, result.Summary);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(42)]
    public void TryFrom_ForeignDetails_ReturnsNull(object? details)
    {
        // Stop nudges and future injection producers carry no handoff metadata - the
        // renderer must fall back to the stripped full text for those.
        Assert.Null(InboxHandoffDetail.TryFrom(details));
    }

    [Fact]
    public void TryFrom_IncompleteEnvelope_Rejected()
    {
        var broken = JsonSerializer.SerializeToElement(new { fromId = "x" });

        Assert.Null(InboxHandoffDetail.TryFrom(broken));
    }

    [Fact]
    public void FormatLabel_UsesSenderTitle()
    {
        Assert.Equal("收到来自 [打招呼] 的消息：--from 拍板保留已落档三处", Sample.FormatLabel());
    }

    [Fact]
    public void FormatLabel_FallsBackToRawIdWithoutTitle()
    {
        var detail = Sample with { FromTitle = null };

        Assert.Equal("收到来自 [89e210e979e2] 的消息：--from 拍板保留已落档三处", detail.FormatLabel());
    }
}
