namespace InsightaAI.Agent.Prompts;

/// <summary>
/// Renders the inbox handoff injection wrapper (Prompts/inbox-handoff.txt). Public surface
/// so the CLI HandoffInbox can use the core prompt-template facility, which is internal to
/// this assembly and reads its embedded resources only. Keep the wording free of angle
/// brackets: the envelope JSON keeps default encoding on purpose so a payload cannot close
/// the reminder wrapper (see HandoffInbox projection).
/// </summary>
public static class InboxInjectionPrompt
{
    /// <summary>Delivery wording surfaced to the model for each envelope kind.</summary>
    public static string DescribeDelivery(string delivery) => delivery switch
    {
        // Protocol words (active/passive) stay recognizable; the sentence adds semantics.
        var d when d == "active" => "active (the sender has woken this session; handle it with priority)",
        var d when d == "passive" => "passive (queued; handle at your own pace, no immediate response required)",
        _ => delivery,
    };

    /// <summary>
    /// Synchronous render: the reminder wrapper is short and HandoffInbox projection is a
    /// synchronous call site; embedding load is in-memory only.
    /// </summary>
    public static string Render(string delivery, string envelopeJson)
    {
        var template = PromptTemplate.Load("inbox-handoff");
        return PromptTemplate.Render(template, new Dictionary<string, string>
        {
            ["delivery"] = DescribeDelivery(delivery),
            ["data"] = envelopeJson,
        });
    }
}
