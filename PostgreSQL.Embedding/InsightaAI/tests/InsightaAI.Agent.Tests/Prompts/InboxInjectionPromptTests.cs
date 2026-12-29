using InsightaAI.Agent.Prompts;

namespace InsightaAI.Agent.Tests.Prompts;

public class InboxInjectionPromptTests
{
    [Fact]
    public void Render_ProducesReminderWrapper_WithEnvelopeAndDeliverySemantics()
    {
        var data = """{"id":"01MBX","summary":"hello"}""";

        var rendered = InboxInjectionPrompt.Render("active", data);

        // Real embedded-resource load; locks template presence and the LF normalization
        // contract (a CRLF saved file must not leak \r into the prompt).
        Assert.DoesNotContain("\r", rendered);
        Assert.StartsWith("<system-reminder>", rendered);
        Assert.Contains("cross-session handoff message", rendered);
        Assert.Contains("active (the sender has woken this session; handle it with priority)", rendered);
        Assert.Contains(data, rendered);
        Assert.EndsWith("</system-reminder>", rendered.TrimEnd());
    }

    [Fact]
    public void Render_Passive_WordingMatchesQueuedSemantics()
    {
        var rendered = InboxInjectionPrompt.Render("passive", "{}");

        Assert.Contains("passive (queued; handle at your own pace", rendered);
        Assert.DoesNotContain("Passive Inbox message", rendered); // legacy inline wording retired
    }

    [Fact]
    public void DescribeDelivery_UnknownValue_PassesThrough()
    {
        Assert.Equal("other", InboxInjectionPrompt.DescribeDelivery("other"));
    }
}
