
using System.CommandLine;
using System.CommandLine.Invocation;
using InsightaAI.Agent.Cli.Services.Inbox;
using Microsoft.Extensions.DependencyInjection;

namespace InsightaAI.Agent.Cli.Commands;

internal static class InboxCommand
{
    public static Command Create(IServiceScopeFactory scopes)
    {
        var command = new Command("inbox", "Send and inspect passive session handoffs (Windows).");
        var send = new Command("send", "Queue a passive handoff with the supplied content.");
        var from = new Option<string>("--from", "Source session ID.") { IsRequired = true };
        var to = new Option<string>("--to", "Target main session ID.") { IsRequired = true };
        var summary = new Option<string>("--summary", "Handoff summary.") { IsRequired = true };
        var body = new Option<string?>("--body", "Optional inline details.");
        var reference = new Option<string?>("--ref", "Optional absolute path to the handoff document.");
        var context = new Option<string?>("--context-id", "Existing chain ID.");
        var reply = new Option<string?>("--reply-to", "Original message ID.");
        var id = new Option<string?>("--id", "Optional ULID to reuse when retrying a send.");
        foreach (var option in new Option[] { from, to, summary, body, reference, context, reply, id })
            send.AddOption(option);
        send.SetHandler(async (InvocationContext invocation) =>
        {
            await ExecuteAsync(invocation, scopes, async inbox =>
            {
                var args = invocation.ParseResult;
                var messageId = await inbox.SendAsync(args.GetValueForOption(from)!, args.GetValueForOption(to)!,
                    args.GetValueForOption(summary)!, args.GetValueForOption(body), args.GetValueForOption(context),
                    args.GetValueForOption(reply), args.GetValueForOption(reference), args.GetValueForOption(id),
                    invocation.GetCancellationToken());
                Console.WriteLine(messageId);
            });
        });

        var list = new Command("list", "List queued message IDs without displaying their contents.");
        var session = new Option<string>("--session", "Target main session ID.") { IsRequired = true };
        list.AddOption(session);
        list.SetHandler(async (InvocationContext invocation) =>
        {
            await ExecuteAsync(invocation, scopes, async inbox =>
            {
                foreach (var item in await inbox.ListPendingAsync(invocation.ParseResult.GetValueForOption(session)!))
                    Console.WriteLine(item);
            });
        });

        command.AddCommand(send);
        command.AddCommand(list);
        return command;
    }

    private static async Task ExecuteAsync(InvocationContext invocation, IServiceScopeFactory scopes,
        Func<HandoffInbox, Task> execute)
    {
        if (!HandoffInbox.IsSupported)
        {
            Console.Error.WriteLine("Inbox is available on Windows in this release.");
            invocation.ExitCode = 1;
            return;
        }

        try
        {
            using var scope = scopes.CreateScope();
            await execute(scope.ServiceProvider.GetRequiredService<HandoffInbox>());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine(error.Message);
            invocation.ExitCode = 1;
        }
    }
}
