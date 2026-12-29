
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Apps.Run;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Cli.Services.Inbox;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Projects;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Tests.Shared;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace InsightaAI.Agent.Cli.Tests;

[Collection("Run telemetry")]
public sealed class HandoffInboxTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "insighta-inbox-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Resume_receives_handoff_without_a_second_user_message()
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, source, target) = await SetUpAsync();
        var id = await inbox.SendAsync(source, target, "Review the migration", "Use the draft.");

        using var logger = LoggerFactory.Create(_ => { });
        using var llm = new MockLlmClient(response: "checked", shortCircuitTitleRequests: true);
        var factory = new InsightaAI.LLM.LlmClientFactory();
        var config = new CliConfig { PrimaryModel = "mock/test-model" };
        config.Models[config.PrimaryModel] = new ModelEntry { ModelId = "test-model", MaxTokens = 128, ContextWindow = 32768 };
        var auth = new AuthConfig();
        auth.Providers["mock"] = new ProviderEntry();
        var application = new RunApplication(storage, new JsonProjectStore(Path.Combine(_root, "projects.json")),
            new AgentFactory(storage, logger, factory), factory, config, auth, (_, _) => llm, inbox: inbox);
        using var output = new StringWriter();

        var result = await application.ExecuteAsync(new RunRequest
        {
            SessionId = target,
            Input = "Check my handoff",
            PermissionPolicy = PermissionPolicy.FullAccess
        }, output);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(llm.Requests.SelectMany(request => request.Messages),
            message => message.Source == InsightaAI.LLM.Models.MessageSource.SystemInjection &&
                message.GetTextContent().Contains(id, StringComparison.Ordinal));
        Assert.Single(output.ToString().Split('\n'), line => line.Contains("\"$type\":\"agentUserPrompt\""));
        var messages = await storage.GetMessagesAsync(target);
        var injected = Assert.Single(messages, message => message.Source == "system_injection");
        // Wrapper wording comes from the core prompt template now (the retired inline
        // "Passive Inbox message" line must not resurface) and carries delivery semantics.
        var injectedText = Assert.IsType<TextContent>(injected.Content[0]).Text;
        Assert.Contains("cross-session handoff message", injectedText);
        Assert.Contains("delivery: passive", injectedText);
        Assert.DoesNotContain("Passive Inbox message", injectedText);
        // Structured metadata for the terminal renderer (InboxHandoffDetail): the reminder
        // payload is LLM-facing, Details carries the friendly label inputs instead. Storage
        // round-trip yields JsonElement - the same shape TryFrom must handle for replay.
        var detail = InboxHandoffDetail.TryFrom(injected.Details);
        Assert.NotNull(detail);
        Assert.Equal(id, detail.EnvelopeId);
        Assert.Equal(source, detail.FromId);
        Assert.Equal("Review the migration", detail.Summary);
        // The same receive pass shrinks the terminal pair: .done stays as a
        // zero-byte tombstone (HasPublished idempotency), the receipt goes
        // (the history now carries the duplicate-delivery protection).
        var done = new FileInfo(MessagePath(target, id) + ".done");
        Assert.True(done.Exists);
        Assert.Equal(0, done.Length);
        Assert.False(File.Exists(MessagePath(target, id) + ".receipt"));
    }

    [Theory]
    [InlineData("system_injection")]
    [InlineData(null)]
    public async Task Reconcile_replays_acknowledgment_after_history_append_without_duplicate_append(string? sourceTag)
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, source, target) = await SetUpAsync();
        var id = await inbox.SendAsync(source, target, "Review");
        var pending = MessagePath(target, id);
        var claim = pending + ".claim-cli-1-" + Guid.NewGuid().ToString("N");
        File.Move(pending, claim);
        const string persistedId = "abc123def456";
        await File.WriteAllTextAsync(pending + ".receipt", JsonSerializer.Serialize(new
        {
            version = 1,
            envelopeId = id,
            endpoint = target,
            messageId = persistedId,
            received = false
        }));
        await storage.AddMessageAtomicallyAsync(target, new MessageRecord
        {
            Id = persistedId,
            Role = "user",
            Source = sourceTag,
            Content = [new TextContent { Text = "Already persisted." }]
        });

        using (inbox.AcquireSession(target))
            Assert.Equal(0, await inbox.ReceiveAsync(target, CancellationToken.None));

        Assert.Equal(persistedId, Assert.Single(await storage.GetMessagesAsync(target)).Id);
        // Sweep shrinks the acknowledged pair: the receipt was flipped to
        // received and the message id is already in the history, so .done
        // becomes a tombstone and the receipt goes away.
        Assert.True(File.Exists(pending + ".done"));
        Assert.Equal(0, new FileInfo(pending + ".done").Length);
        Assert.False(File.Exists(pending + ".receipt"));
        Assert.False(File.Exists(claim));
    }

    [Fact]
    public async Task Sweep_keeps_terminal_files_without_history_evidence()
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, _, target) = await SetUpAsync();
        var id = UlidGenerator.NewId();
        Directory.CreateDirectory(Path.Combine(_root, "inbox", target, "handoff"));
        // No queued envelope: simulate a consumed pair whose message never made
        // it into the visible history. The sweep must stay conservative.
        await File.WriteAllTextAsync(MessagePath(target, id) + ".done", "{}");
        var receiptPath = MessagePath(target, id) + ".receipt";
        await File.WriteAllTextAsync(receiptPath, JsonSerializer.Serialize(new
        {
            version = 1,
            envelopeId = id,
            endpoint = target,
            messageId = "deadbeef1234",
            received = true
        }));
        // Failed and dead files are the only death record: the sweep must keep
        // them even though their envelope never reached a history.
        await File.WriteAllTextAsync(MessagePath(target, id) + ".failed", "{}");
        await File.WriteAllTextAsync(MessagePath(target, id) + ".dead", "{}");
        Assert.Empty(await storage.GetMessagesAsync(target));

        using (inbox.AcquireSession(target))
            await inbox.ReceiveAsync(target, CancellationToken.None);

        Assert.True(File.Exists(MessagePath(target, id) + ".done"));
        Assert.True(File.Exists(receiptPath));
        Assert.True(File.Exists(MessagePath(target, id) + ".failed"));
        Assert.True(File.Exists(MessagePath(target, id) + ".dead"));
    }

    [Fact]
    public async Task Second_receiver_waits_for_an_unreceipted_claim_lease_to_expire()
    {
        if (!HandoffInbox.IsSupported) return;
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
        var (storage, inbox, source, target) = await SetUpAsync(clock);
        var id = await inbox.SendAsync(source, target, "Review");
        var pending = MessagePath(target, id);
        var claim = $"{pending}.claim-cli-{clock.GetUtcNow().ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";
        using (inbox.AcquireSession(target))
            File.Move(pending, claim);

        var other = new HandoffInbox(storage, Path.Combine(_root, "inbox"), clock);
        clock.Advance(TimeSpan.FromMinutes(9));
        using (other.AcquireSession(target))
            Assert.Equal(0, await other.ReceiveAsync(target, CancellationToken.None));
        Assert.True(File.Exists(claim));
        Assert.False(File.Exists(pending + ".receipt"));
        Assert.Empty(await storage.GetMessagesAsync(target));

        clock.Advance(TimeSpan.FromMinutes(1));
        using (other.AcquireSession(target))
            Assert.Equal(1, await other.ReceiveAsync(target, CancellationToken.None));
        Assert.False(File.Exists(claim));
        // Swept in the same pass: .done becomes a tombstone, the receipt goes.
        Assert.True(File.Exists(pending + ".done"));
        Assert.Equal(0, new FileInfo(pending + ".done").Length);
        Assert.False(File.Exists(pending + ".receipt"));
        Assert.Single(await storage.GetMessagesAsync(target));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"version\":2,\"received\":false}")]
    public async Task Malformed_receipt_blocks_delivery_and_is_listed_with_its_path(string contents)
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, source, target) = await SetUpAsync();
        var id = await inbox.SendAsync(source, target, "Review");
        var pending = MessagePath(target, id);
        var receiptPath = pending + ".receipt";
        await File.WriteAllTextAsync(receiptPath, contents);

        using (inbox.AcquireSession(target))
        {
            var error = await Assert.ThrowsAsync<IOException>(() => inbox.ReceiveAsync(target, CancellationToken.None));
            Assert.Contains("held for recovery", error.Message);
            Assert.Contains(receiptPath, error.Message);
            Assert.Contains("Restore a known-good receipt", error.Message);
        }

        var queued = Assert.Single(await inbox.ListPendingAsync(target));
        Assert.Equal("handoff", queued.Type);
        Assert.Equal(id, queued.Id);
        Assert.Equal(InboxEntryState.HeldForRecovery, queued.State);
        Assert.Equal(receiptPath, queued.ReceiptPath);
        Assert.True(File.Exists(pending));
        Assert.Equal(contents, await File.ReadAllTextAsync(receiptPath));
        Assert.Empty(await storage.GetMessagesAsync(target));
    }

    [Fact]
    public async Task Invalid_envelope_is_quarantined_and_wrong_target_is_failed()
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, source, target) = await SetUpAsync();
        var bad = MessagePath(target, await inbox.SendAsync(source, target, "Bad envelope"));
        await File.WriteAllTextAsync(bad, "{");
        var mismatch = MessagePath(target, await inbox.SendAsync(source, target, "Wrong target"));
        var envelope = (await ReadObjectAsync(mismatch))!;
        var otherTarget = await storage.CreateSessionAsync("test-model", "mock");
        envelope["to"]!["endpoint"] = otherTarget.Id;
        await File.WriteAllTextAsync(mismatch, envelope.ToJsonString());

        using (inbox.AcquireSession(target))
            Assert.Equal(0, await inbox.ReceiveAsync(target, CancellationToken.None));

        Assert.False(File.Exists(bad));
        Assert.True(File.Exists(bad + ".dead"));
        Assert.False(File.Exists(mismatch));
        var failed = await ReadObjectAsync(mismatch + ".failed");
        Assert.Equal("target_mismatch", failed!["_failure"]!["code"]!.GetValue<string>());
        Assert.Empty(await storage.GetMessagesAsync(target));
    }

    [Fact]
    public async Task Handoff_send_and_wire_validation_both_reject_self_send()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        Assert.Throws<ArgumentException>(() => { _ = inbox.SendAsync(target, target, "Self send"); });
        var pending = MessagePath(target, await inbox.SendAsync(source, target, "Review"));
        var envelope = (await ReadObjectAsync(pending))!;
        envelope["from"]!["id"] = target;
        await File.WriteAllTextAsync(pending, envelope.ToJsonString());

        using (inbox.AcquireSession(target))
            Assert.Equal(0, await inbox.ReceiveAsync(target, CancellationToken.None));
        Assert.True(File.Exists(pending + ".dead"));
    }

    [Fact]
    public async Task Send_enforces_the_queue_limit_at_32_envelopes()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        for (var index = 0; index < 32; index++)
            await inbox.SendAsync(source, target, $"Review {index}");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => inbox.SendAsync(source, target, "Overflow"));
        Assert.Contains("32 queued", error.Message);
        Assert.Equal(32, (await inbox.ListPendingAsync(target)).Count);
    }

    [Fact]
    public async Task Send_enforces_envelope_size_at_64_KiB()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync(new TestClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z")));
        const string reference = "C:/docs/";
        var baseline = await inbox.SendAsync(source, target, "Review", referencePath: reference);
        var overhead = new FileInfo(MessagePath(target, baseline)).Length;
        var exact = reference + new string('x', checked((int)(64 * 1024 - overhead)));
        var accepted = await inbox.SendAsync(source, target, "Review", referencePath: exact);

        Assert.Equal(64 * 1024, new FileInfo(MessagePath(target, accepted)).Length);
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            inbox.SendAsync(source, target, "Review", referencePath: exact + "x"));
        Assert.Contains("64 KiB", error.Message);
        Assert.Equal(2, (await inbox.ListPendingAsync(target)).Count);
    }

    [Fact]
    public async Task Send_enforces_body_bytes_at_8_KiB()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        var body = new string('你', 2730) + "ab";
        await inbox.SendAsync(source, target, "Review", body);

        await Assert.ThrowsAsync<ArgumentException>(() => inbox.SendAsync(source, target, "Review", body + "x"));
        Assert.Single(await inbox.ListPendingAsync(target));
    }

    [Fact]
    public async Task Send_enforces_summary_at_200_Unicode_runes()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        var summary = string.Concat(Enumerable.Repeat("😀", 200));
        await inbox.SendAsync(source, target, summary);

        await Assert.ThrowsAsync<ArgumentException>(() => inbox.SendAsync(source, target, summary + "x"));
        Assert.Single(await inbox.ListPendingAsync(target));
    }

    [Fact]
    public async Task Reconcile_does_not_confirm_intent_without_history()
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, source, target) = await SetUpAsync();
        var id = await inbox.SendAsync(source, target, "Review");
        var pending = MessagePath(target, id);
        var claim = pending + ".claim-cli-1-" + Guid.NewGuid().ToString("N");
        File.Move(pending, claim);
        const string messageId = "abc123def456";
        await File.WriteAllTextAsync(pending + ".receipt", JsonSerializer.Serialize(new
        {
            version = 1,
            envelopeId = id,
            endpoint = target,
            messageId,
            received = false
        }));
        using var handle = inbox.AcquireSession(target);
        Assert.Equal(0, await inbox.ReceiveAsync(target, CancellationToken.None, reconcileOnly: true));
        Assert.Empty(await storage.GetMessagesAsync(target));
        Assert.True(File.Exists(claim));
        Assert.Equal(1, await inbox.ReceiveAsync(target, CancellationToken.None));
        Assert.Equal(messageId, Assert.Single(await storage.GetMessagesAsync(target)).Id);
    }

    [Fact]
    public async Task Reusing_a_published_id_cannot_send_to_a_second_session()
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, source, target) = await SetUpAsync();
        var secondTarget = (await storage.CreateSessionAsync("model", "provider")).Id;
        var id = await inbox.SendAsync(source, target, "Review");
        using (inbox.AcquireSession(target))
            Assert.Equal(1, await inbox.ReceiveAsync(target, CancellationToken.None));

        Assert.Equal(id, await inbox.SendAsync(source, secondTarget, "Duplicate", id: id));
        Assert.Empty(await inbox.ListPendingAsync(secondTarget));
    }

    [Fact]
    public async Task Receiver_defers_ask_and_fails_refused_without_adding_history()
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, source, target) = await SetUpAsync();
        var id = await inbox.SendAsync(source, target, "secret for manual approval");
        var pending = MessagePath(target, id);
        var config = Path.Combine(_root, "inbox", "config.json");

        async Task SetPolicyAsync(string policy) =>
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new
            {
                version = 1,
                inbound = new Dictionary<string, object> { [target] = new { handoff = policy } }
            }));

        using var handle = inbox.AcquireSession(target);
        await SetPolicyAsync("ask");
        Assert.Equal(0, await inbox.ReceiveAsync(target, CancellationToken.None));
        Assert.True(File.Exists(pending));
        await SetPolicyAsync("refuse");
        Assert.Equal(0, await inbox.ReceiveAsync(target, CancellationToken.None));
        Assert.True(File.Exists(pending + ".failed"));
        Assert.Empty(await storage.GetMessagesAsync(target));
    }

    [Fact]
    public async Task Notification_targets_parent_and_carries_a_passive_invocation_reference()
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, _, parent) = await SetUpAsync();
        var invocation = Guid.NewGuid().ToString("N");
        var child = await storage.CreateSessionAsync("model", "provider", parentSessionId: parent);
        var id = await inbox.NotifyParentAsync(parent, child.Id, invocation, "insighta", "completed", CancellationToken.None);

        var queued = Assert.Single(await inbox.ListPendingAsync(parent));
        Assert.Equal("subagent", queued.Type);
        Assert.Equal(id!, queued.Id);
        using (inbox.AcquireSession(parent))
            Assert.Equal(1, await inbox.ReceiveAsync(parent, CancellationToken.None));
        var message = Assert.Single(await storage.GetMessagesAsync(parent));
        var text = Assert.IsType<TextContent>(Assert.Single(message.Content)).Text;
        Assert.Contains(invocation, text);
        Assert.Contains(child.Id, text);
        Assert.Empty(await storage.GetMessagesAsync(child.Id));
    }

    [Fact]
    public async Task Competing_writer_and_delete_use_the_session_lock()
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, source, target) = await SetUpAsync();
        var id = await inbox.SendAsync(source, target, "Review");
        using (inbox.AcquireSession(target))
        {
            Assert.Throws<IOException>(() => inbox.AcquireSession(target));
            await Assert.ThrowsAsync<IOException>(() => inbox.DeleteSessionAsync(target));
        }
        await inbox.DeleteSessionAsync(target);
        Assert.Null(await storage.GetMainSessionAsync(target));
        // The session is gone: the queue entries were failed and the whole
        // inbox subtree is removed so dead sessions stop feeding HasPublished.
        // Re-publication to a deleted session is blocked by the target
        // existence check in PublishAsync, not by the terminal files.
        Assert.False(Directory.Exists(Path.Combine(_root, "inbox", target)));
        Assert.False(File.Exists(MessagePath(target, id) + ".failed"));
        // The consumed envelope's id lock slot is reclaimed along with the subtree.
        Assert.False(File.Exists(Path.Combine(_root, "_locks", $"id-{id}.lock")));
    }

    [Fact]
    public async Task Session_lock_can_be_reacquired_after_another_process_is_killed()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, _, target) = await SetUpAsync();
        using (inbox.AcquireSession(target)) { }
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.Environment["INSIGHTA_TEST_INBOX_LOCK"] = Path.Combine(_root, "inbox", "_locks", $"session-{target}.lock");
        foreach (var argument in new[]
        {
            "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference = 'Stop'; " +
            "$file = [IO.File]::Open($env:INSIGHTA_TEST_INBOX_LOCK, 'Open', 'ReadWrite', 'ReadWrite'); " +
            "$file.Lock(0, 1); [Console]::WriteLine('held'); [Threading.Thread]::Sleep(30000)"
        })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            Assert.Equal("held", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Throws<IOException>(() => inbox.AcquireSession(target));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync();
            await stderr;
        }
        using var recovered = inbox.AcquireSession(target);
    }

    [Fact]
    public async Task Send_tool_rejects_non_string_arguments()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        var tool = new SessionSendTool(inbox);
        var context = new ToolExecutionContext { AgentId = "source", ToolCallId = "call", SessionId = source };
        var result = await tool.ExecuteAsync(new Dictionary<string, object>
        {
            ["target"] = target,
            ["summary"] = "Review",
            ["body"] = 42
        }, context);

        Assert.True(result.IsError);
        Assert.Equal("'body' must be a string.", Assert.IsType<InsightaAI.LLM.Models.TextBlock>(Assert.Single(result.Content)).Text);
        Assert.Empty(await inbox.ListPendingAsync(target));
    }

    [Fact]
    public async Task Send_tool_keeps_the_full_body_in_the_envelope()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        var full = string.Concat(Enumerable.Repeat("😀", 200)) + "Keep this in the envelope";
        var tool = new SessionSendTool(inbox);
        var context = new ToolExecutionContext { AgentId = "source", ToolCallId = "call", SessionId = source };
        var result = await tool.ExecuteAsync(new Dictionary<string, object>
        {
            ["target"] = target,
            ["summary"] = "Review",
            ["body"] = full
        }, context);

        Assert.False(result.IsError);
        var entry = Assert.Single(await inbox.ListPendingAsync(target));
        var envelope = await ReadObjectAsync(MessagePath(target, entry.Id));
        Assert.Equal(full, envelope!["body"]!.GetValue<string>());
    }

    [Fact]
    public async Task Send_tool_active_flips_envelope_delivery()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        var tool = new SessionSendTool(inbox);
        var context = new ToolExecutionContext { AgentId = "source", ToolCallId = "call", SessionId = source };

        var activeResult = await tool.ExecuteAsync(new Dictionary<string, object>
        {
            ["target"] = target,
            ["summary"] = "Active me",
            ["active"] = true
        }, context);
        Assert.False(activeResult.IsError,
            string.Join(" | ", activeResult.Content.Select(c => Assert.IsType<InsightaAI.LLM.Models.TextBlock>(c).Text)));
        var passiveResult = await tool.ExecuteAsync(new Dictionary<string, object>
        {
            ["target"] = target,
            ["summary"] = "Passive me"
        }, context);
        Assert.False(passiveResult.IsError);

        var entries = await inbox.ListPendingAsync(target);
        Assert.Equal(2, entries.Count());
        var envelopes = new List<JsonObject>();
        foreach (var e in entries)
        {
            var obj = await ReadObjectAsync(MessagePath(target, e.Id));
            Assert.NotNull(obj);
            envelopes.Add(obj!);
        }
        var activeEnvelope = Assert.Single(envelopes, e => e["summary"]!.GetValue<string>() == "Active me");
        Assert.Equal("active", activeEnvelope["delivery"]!.GetValue<string>());
        var passiveEnvelope = Assert.Single(envelopes, e => e["summary"]!.GetValue<string>() == "Passive me");
        Assert.Equal("passive", passiveEnvelope["delivery"]!.GetValue<string>());

        var activeText = string.Join(" ", activeResult.Content.Select(c => Assert.IsType<InsightaAI.LLM.Models.TextBlock>(c).Text));
        using (var doc = JsonDocument.Parse(activeText))
            Assert.Equal("active", doc.RootElement.GetProperty("delivery").GetString());
    }

    [Fact]
    public async Task SendAsync_rejects_non_handoff_delivery()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();

        var rogue = InboxEnvelope.Handoff(source, target, "Rogue delivery") with { Delivery = "email" };
        await Assert.ThrowsAsync<ArgumentException>(() => inbox.SendAsync(rogue));
        Assert.Empty(await inbox.ListPendingAsync(target));
    }

    [Fact]
    public async Task Send_tool_reports_error_on_non_boolean_active()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        var tool = new SessionSendTool(inbox);
        var context = new ToolExecutionContext { AgentId = "source", ToolCallId = "call", SessionId = source };

        var result = await tool.ExecuteAsync(new Dictionary<string, object>
        {
            ["target"] = target,
            ["summary"] = "Bad active",
            ["active"] = "yes"
        }, context);

        Assert.True(result.IsError);
        var text = string.Join(" ", result.Content.Select(c => Assert.IsType<InsightaAI.LLM.Models.TextBlock>(c).Text));
        Assert.Contains("must be a boolean", text);
        Assert.Empty(await inbox.ListPendingAsync(target));
    }

    [Fact]
    public async Task Send_tool_accepts_the_wake_alias_as_active()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        var tool = new SessionSendTool(inbox);
        var context = new ToolExecutionContext { AgentId = "source", ToolCallId = "call", SessionId = source };

        // "wake" is the pre-rename alias of "active": old callers keep working
        // and the envelope still carries the new delivery value.
        var result = await tool.ExecuteAsync(new Dictionary<string, object>
        {
            ["target"] = target,
            ["summary"] = "Legacy alias",
            ["wake"] = true
        }, context);
        Assert.False(result.IsError,
            string.Join(" | ", result.Content.Select(c => Assert.IsType<InsightaAI.LLM.Models.TextBlock>(c).Text)));

        var entries = await inbox.ListPendingAsync(target);
        var obj = await ReadObjectAsync(MessagePath(target, Assert.Single(entries).Id));
        Assert.Equal("active", obj!["delivery"]!.GetValue<string>());
    }

    [Fact]
    public async Task Send_tool_prefers_active_over_a_malformed_wake_value()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        var tool = new SessionSendTool(inbox);
        var context = new ToolExecutionContext { AgentId = "source", ToolCallId = "call", SessionId = source };

        // active=true short-circuits the alias read: a malformed legacy "wake"
        // value is ignored instead of throwing.
        var result = await tool.ExecuteAsync(new Dictionary<string, object>
        {
            ["target"] = target,
            ["summary"] = "Prefer active",
            ["active"] = true,
            ["wake"] = "yes"
        }, context);
        Assert.False(result.IsError,
            string.Join(" | ", result.Content.Select(c => Assert.IsType<InsightaAI.LLM.Models.TextBlock>(c).Text)));

        var entries = await inbox.ListPendingAsync(target);
        var obj = await ReadObjectAsync(MessagePath(target, Assert.Single(entries).Id));
        Assert.Equal("active", obj!["delivery"]!.GetValue<string>());
    }

    [Fact]
    public async Task Sweep_survives_a_locked_done_file_and_keeps_the_pair()
    {
        if (!HandoffInbox.IsSupported) return;
        var (storage, inbox, _, target) = await SetUpAsync();
        var id = UlidGenerator.NewId();
        Directory.CreateDirectory(Path.Combine(_root, "inbox", target, "handoff"));
        var donePath = MessagePath(target, id) + ".done";
        await File.WriteAllTextAsync(donePath, "{}");
        var receiptPath = MessagePath(target, id) + ".receipt";
        await File.WriteAllTextAsync(receiptPath, JsonSerializer.Serialize(new
        {
            version = 1,
            envelopeId = id,
            endpoint = target,
            messageId = "deadbeef1234",
            received = true
        }));
        await storage.AddMessageAtomicallyAsync(target, new MessageRecord
        {
            Id = "deadbeef1234",
            Role = "user",
            Content = [new TextContent { Text = "Delivered." }]
        });

        // A held handle without FILE_SHARE_WRITE must not fail the receive
        // pass after the messages were already delivered: the sweep skips the
        // pair and logs instead of throwing.
        using var handle = File.Open(donePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using (inbox.AcquireSession(target))
            Assert.Equal(0, await inbox.ReceiveAsync(target, CancellationToken.None));

        Assert.Equal("{}", await File.ReadAllTextAsync(donePath));
        Assert.True(File.Exists(receiptPath));
    }

    private string MessagePath(string target, string id) => Path.Combine(_root, "inbox", target, "handoff", $"{id}.json");

    private static async Task<JsonObject?> ReadObjectAsync(string file) =>
        JsonNode.Parse(await File.ReadAllTextAsync(file))?.AsObject();

    private async Task<(ISessionManager Storage, HandoffInbox Inbox, string Source, string Target)> SetUpAsync(TimeProvider? clock = null)
    {
        var storage = TestSessionStorage.CreateManager(Path.Combine(_root, "sessions"), "sqlite");
        var inbox = new HandoffInbox(storage, Path.Combine(_root, "inbox"), clock);
        var source = await storage.CreateSessionAsync("test-model", "mock");
        var target = await storage.CreateSessionAsync("test-model", "mock");
        return (storage, inbox, source.Id, target.Id);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_root, "sessions", "insighta.db"),
                Cache = SqliteCacheMode.Private
            };
            using var connection = new SqliteConnection(builder.ToString());
            SqliteConnection.ClearPool(connection);
            Directory.Delete(_root, recursive: true);
        }
    }
}
