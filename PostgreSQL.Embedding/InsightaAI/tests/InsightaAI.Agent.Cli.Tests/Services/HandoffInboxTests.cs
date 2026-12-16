
using System.Diagnostics;
using System.Text.Json;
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
            SessionId = target, Input = "Check my handoff", PermissionPolicy = PermissionPolicy.FullAccess
        }, output);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(llm.Requests.SelectMany(request => request.Messages),
            message => message.Source == InsightaAI.LLM.Models.MessageSource.SystemInjection &&
                message.GetTextContent().Contains(id, StringComparison.Ordinal));
        Assert.Single(output.ToString().Split('\n'), line => line.Contains("\"$type\":\"agentUserPrompt\""));
        var messages = await storage.GetMessagesAsync(target);
        Assert.Single(messages, message => message.Source == "system_injection");
        Assert.True(File.Exists(MessagePath(target, id) + ".done"));
    }

    [Fact]
    public async Task Reconcile_replays_acknowledgment_after_history_append_without_duplicate_append()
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
            version = 1, envelopeId = id, endpoint = target, messageId = persistedId, received = false
        }));
        await storage.AddMessageAtomicallyAsync(target, new MessageRecord
        {
            Id = persistedId, Role = "user", Source = "system_injection",
            Content = [new TextContent { Text = "Already persisted." }]
        });

        using (inbox.AcquireSession(target))
            Assert.Equal(0, await inbox.ReceiveAsync(target, CancellationToken.None));

        Assert.Equal(persistedId, Assert.Single(await storage.GetMessagesAsync(target)).Id);
        Assert.True(File.Exists(pending + ".done"));
        Assert.False(File.Exists(claim));
        using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(pending + ".receipt"));
        Assert.True(receipt.RootElement.GetProperty("received").GetBoolean());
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
            version = 1, envelopeId = id, endpoint = target, messageId, received = false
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

        Assert.Equal(new[] { $"subagent/{id}" }, await inbox.ListPendingAsync(parent));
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
        Assert.True(File.Exists(MessagePath(target, id) + ".failed"));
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
    public async Task Send_tool_requires_approval_before_writing()
    {
        if (!HandoffInbox.IsSupported) return;
        var (_, inbox, source, target) = await SetUpAsync();
        var args = new Dictionary<string, object> { ["target"] = target, ["summary"] = "Review" };
        var context = new ToolExecutionContext { AgentId = "source", ToolCallId = "call", SessionId = source };
        var denied = new SessionSendTool(inbox, (_, _, _) => Task.FromResult("Cancel"));
        var approved = new SessionSendTool(inbox, (_, _, _) => Task.FromResult("Send"));

        Assert.True((await denied.ExecuteAsync(args, context)).IsError);
        Assert.Empty(await inbox.ListPendingAsync(target));
        Assert.False((await approved.ExecuteAsync(args, context)).IsError);
        Assert.Single(await inbox.ListPendingAsync(target));
    }

    private string MessagePath(string target, string id) => Path.Combine(_root, "inbox", target, "handoff", $"{id}.json");

    private async Task<(ISessionManager Storage, HandoffInbox Inbox, string Source, string Target)> SetUpAsync()
    {
        var storage = TestSessionStorage.CreateManager(Path.Combine(_root, "sessions"), "sqlite");
        var inbox = new HandoffInbox(storage, Path.Combine(_root, "inbox"));
        var source = await storage.CreateSessionAsync("test-model", "mock");
        var target = await storage.CreateSessionAsync("test-model", "mock");
        return (storage, inbox, source.Id, target.Id);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_root, "sessions", "insighta.db"), Cache = SqliteCacheMode.Private
            };
            using var connection = new SqliteConnection(builder.ToString());
            SqliteConnection.ClearPool(connection);
            Directory.Delete(_root, recursive: true);
        }
    }
}
