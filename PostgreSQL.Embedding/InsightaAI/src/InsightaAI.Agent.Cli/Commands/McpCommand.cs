using System.CommandLine;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Cli.Services.AgentHost;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.Local;
using InsightaAI.Agent.Mcp.OAuth;
using ModelContextProtocol.Client;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>
/// mcp command - manage MCP server configuration.
/// </summary>
public class McpCommand
{
    private static readonly string GlobalMcpConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".agents",
        "mcp.json");

    private static readonly string ProjectMcpConfigPath = Path.Combine(
        Directory.GetCurrentDirectory(),
        ".agents",
        "mcp.json");

    /// <summary>
/// Builds the mcp command tree.
    /// </summary>
    public Command Create()
    {
        var command = new Command("mcp", CliStrings.McpDescription);

// list subcommand.
        var listCommand = new Command("list", CliStrings.McpListDescription);
        var listScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescription);
        var listJsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        listCommand.AddOption(listScopeOption);
        listCommand.AddOption(listJsonOption);
        listCommand.SetHandler((scope, json) => ListAsync(scope, json), listScopeOption, listJsonOption);

// add subcommand.
        var addCommand = new Command("add", CliStrings.McpAddDescription);
        var nameArgument = new Argument<string>("name", CliStrings.McpNameArgumentDescription);
        var transportOption = new Option<string>("--transport", () => "stdio", CliStrings.McpTransportOptionDescription);
        var commandOption = new Option<string?>("--command", CliStrings.McpCommandOptionDescription);
        var argsOption = new Option<string?>("--args", CliStrings.McpArgsOptionDescription);
        var urlOption = new Option<string?>("--url", CliStrings.McpUrlOptionDescription);
        var descriptionOption = new Option<string?>("--description", CliStrings.McpDescriptionOptionDescription);
        var addScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescriptionWithDefault);
        var envOption = new Option<string[]>("--env", () => Array.Empty<string>(), CliStrings.McpEnvOptionDescription);
        envOption.AllowMultipleArgumentsPerToken = true;
        var headerOption = new Option<string[]>("--header", () => Array.Empty<string>(), CliStrings.McpHeaderOptionDescription);
        headerOption.AllowMultipleArgumentsPerToken = true;
        var forceOption = new Option<bool>("--force", CliStrings.McpForceOptionDescription);

        var addAuthOption = new Option<string?>("--auth", CliStrings.McpAuthOptionDescription);
        var addOauthScopesOption = new Option<string[]>("--oauth-scopes", () => Array.Empty<string>(), CliStrings.McpOauthScopesOptionDescription);
        addOauthScopesOption.AllowMultipleArgumentsPerToken = true;

        addCommand.AddArgument(nameArgument);
        addCommand.AddOption(transportOption);
        addCommand.AddOption(commandOption);
        addCommand.AddOption(argsOption);
        addCommand.AddOption(urlOption);
        addCommand.AddOption(descriptionOption);
        addCommand.AddOption(addScopeOption);
        addCommand.AddOption(envOption);
        addCommand.AddOption(headerOption);
        addCommand.AddOption(forceOption);
        addCommand.AddOption(addAuthOption);
        addCommand.AddOption(addOauthScopesOption);

        addCommand.SetHandler(async ctx =>
        {
            var parse = ctx.ParseResult;
            await AddAsync(
                parse.GetValueForArgument(nameArgument),
                parse.GetValueForOption(transportOption)!,
                parse.GetValueForOption(commandOption),
                parse.GetValueForOption(argsOption),
                parse.GetValueForOption(urlOption),
                parse.GetValueForOption(descriptionOption),
                parse.GetValueForOption(envOption) ?? [],
                parse.GetValueForOption(headerOption) ?? [],
                parse.GetValueForOption(forceOption),
                parse.GetValueForOption(addScopeOption),
                parse.GetValueForOption(addAuthOption),
                parse.GetValueForOption(addOauthScopesOption) ?? []);
            if (Environment.ExitCode != 0) ctx.ExitCode = Environment.ExitCode;
        });

// remove subcommand.
        var removeCommand = new Command("remove", CliStrings.McpRemoveDescription);
        var removeNameArgument = new Argument<string>("name", CliStrings.McpNameArgumentDescription);
        var removeScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescription);
        removeCommand.AddArgument(removeNameArgument);
        removeCommand.AddOption(removeScopeOption);
        removeCommand.SetHandler(async ctx =>
        {
            var parse = ctx.ParseResult;
            await RemoveAsync(
                parse.GetValueForArgument(removeNameArgument),
                parse.GetValueForOption(removeScopeOption));
            if (Environment.ExitCode != 0) ctx.ExitCode = Environment.ExitCode;
        });

// update subcommand (partial update; only provided fields are overwritten).
        var updateCommand = new Command("update", CliStrings.McpUpdateDescription);
        var updateNameArgument = new Argument<string>("name", CliStrings.McpNameArgumentDescription);
        var updateTransportOption = new Option<string?>("--transport", CliStrings.McpTransportOptionDescription);
        var updateCommandOption = new Option<string?>("--command", CliStrings.McpCommandOptionDescription);
        var updateArgsOption = new Option<string?>("--args", CliStrings.McpArgsOptionDescription);
        var updateUrlOption = new Option<string?>("--url", CliStrings.McpUrlOptionDescription);
        var updateDescriptionOption = new Option<string?>("--description", CliStrings.McpDescriptionOptionDescription);
        var updateEnvOption = new Option<string[]>("--env", () => Array.Empty<string>(), CliStrings.McpEnvOptionDescription);
        updateEnvOption.AllowMultipleArgumentsPerToken = true;
        var updateHeaderOption = new Option<string[]>("--header", () => Array.Empty<string>(), CliStrings.McpHeaderOptionDescription);
        updateHeaderOption.AllowMultipleArgumentsPerToken = true;
        var updateClearEnvOption = new Option<bool>("--clear-env", CliStrings.McpClearEnvOptionDescription);
        var updateClearHeaderOption = new Option<bool>("--clear-header", CliStrings.McpClearHeaderOptionDescription);
        var updateEnabledOption = new Option<bool?>("--enabled", CliStrings.McpEnabledOptionDescription);
        var updateScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescriptionWithDefault);
        var updateAuthOption = new Option<string?>("--auth", CliStrings.McpAuthOptionDescription);
        var updateOauthScopesOption = new Option<string[]>("--oauth-scopes", () => Array.Empty<string>(), CliStrings.McpOauthScopesOptionDescription);
        updateOauthScopesOption.AllowMultipleArgumentsPerToken = true;
        var updateClearAuthOption = new Option<bool>("--clear-auth", CliStrings.McpClearAuthOptionDescription);

        updateCommand.AddArgument(updateNameArgument);
        updateCommand.AddOption(updateTransportOption);
        updateCommand.AddOption(updateCommandOption);
        updateCommand.AddOption(updateArgsOption);
        updateCommand.AddOption(updateUrlOption);
        updateCommand.AddOption(updateDescriptionOption);
        updateCommand.AddOption(updateEnvOption);
        updateCommand.AddOption(updateHeaderOption);
        updateCommand.AddOption(updateClearEnvOption);
        updateCommand.AddOption(updateClearHeaderOption);
        updateCommand.AddOption(updateEnabledOption);
        updateCommand.AddOption(updateScopeOption);
        updateCommand.AddOption(updateAuthOption);
        updateCommand.AddOption(updateOauthScopesOption);
        updateCommand.AddOption(updateClearAuthOption);

        updateCommand.SetHandler(async ctx =>
        {
            var parse = ctx.ParseResult;
            await UpdateAsync(
                parse.GetValueForArgument(updateNameArgument),
                parse.GetValueForOption(updateTransportOption),
                parse.GetValueForOption(updateCommandOption),
                parse.GetValueForOption(updateArgsOption),
                parse.GetValueForOption(updateUrlOption),
                parse.GetValueForOption(updateDescriptionOption),
                parse.GetValueForOption(updateEnvOption) ?? [],
                parse.GetValueForOption(updateHeaderOption) ?? [],
                parse.GetValueForOption(updateClearEnvOption),
                parse.GetValueForOption(updateClearHeaderOption),
                parse.GetValueForOption(updateEnabledOption),
                parse.GetValueForOption(updateScopeOption),
                parse.GetValueForOption(updateAuthOption),
                parse.GetValueForOption(updateOauthScopesOption) ?? [],
                parse.GetValueForOption(updateClearAuthOption));
            if (Environment.ExitCode != 0) ctx.ExitCode = Environment.ExitCode;
        });

// test subcommand (connectivity + capability check, budget ~8s).
        var testCommand = new Command("test", CliStrings.McpTestDescription);
        var testNameArgument = new Argument<string>("name", CliStrings.McpNameArgumentDescription);
        var testScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescription);
        var testTimeoutOption = new Option<int>("--timeout", () => 15, CliStrings.McpTestTimeoutOptionDescription);
        var testJsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        testCommand.AddArgument(testNameArgument);
        testCommand.AddOption(testScopeOption);
        testCommand.AddOption(testTimeoutOption);
        testCommand.AddOption(testJsonOption);
        testCommand.SetHandler(async ctx =>
        {
            var parse = ctx.ParseResult;
            await TestAsync(
                parse.GetValueForArgument(testNameArgument),
                parse.GetValueForOption(testScopeOption),
                parse.GetValueForOption(testTimeoutOption),
                parse.GetValueForOption(testJsonOption));
            if (Environment.ExitCode != 0) ctx.ExitCode = Environment.ExitCode;
        });

// login / logout subcommands (OAuth authorization + local token lifecycle).
        var loginCommand = new Command("login", CliStrings.McpLoginDescription);
        var loginNameArgument = new Argument<string>("name", CliStrings.McpNameArgumentDescription);
        var loginScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescriptionWithDefault);
        var loginTimeoutOption = new Option<int>("--timeout", () => 180, CliStrings.McpLoginTimeoutOptionDescription);
        var loginJsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        loginCommand.AddArgument(loginNameArgument);
        loginCommand.AddOption(loginScopeOption);
        loginCommand.AddOption(loginTimeoutOption);
        loginCommand.AddOption(loginJsonOption);
        loginCommand.SetHandler(async ctx =>
        {
            var parse = ctx.ParseResult;
            await LoginAsync(
                parse.GetValueForArgument(loginNameArgument),
                parse.GetValueForOption(loginScopeOption),
                parse.GetValueForOption(loginTimeoutOption),
                parse.GetValueForOption(loginJsonOption));
            if (Environment.ExitCode != 0) ctx.ExitCode = Environment.ExitCode;
        });

        var logoutCommand = new Command("logout", CliStrings.McpLogoutDescription);
        var logoutNameArgument = new Argument<string>("name", CliStrings.McpNameArgumentDescription);
        var logoutScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescriptionWithDefault);
        var logoutJsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        logoutCommand.AddArgument(logoutNameArgument);
        logoutCommand.AddOption(logoutScopeOption);
        logoutCommand.AddOption(logoutJsonOption);
        logoutCommand.SetHandler(async ctx =>
        {
            var parse = ctx.ParseResult;
            await LogoutAsync(
                parse.GetValueForArgument(logoutNameArgument),
                parse.GetValueForOption(logoutScopeOption),
                parse.GetValueForOption(logoutJsonOption));
            if (Environment.ExitCode != 0) ctx.ExitCode = Environment.ExitCode;
        });

        command.AddCommand(listCommand);
        command.AddCommand(addCommand);
        command.AddCommand(updateCommand);
        command.AddCommand(removeCommand);
        command.AddCommand(testCommand);
        command.AddCommand(loginCommand);
        command.AddCommand(logoutCommand);

        return command;
    }

    /// <summary>
/// Loads provider instances.
    /// </summary>
    private static List<(string Scope, JsonMcpServerProvider Provider)> GetProviders(string? scope)
    {
        var providers = new List<(string, JsonMcpServerProvider)>();

        if (scope == null || scope == "global")
        {
            providers.Add(("Global", new JsonMcpServerProvider(GlobalMcpConfigPath, "global")));
        }

        if (scope == null || scope == "project")
        {
            providers.Add(("Project", new JsonMcpServerProvider(ProjectMcpConfigPath, "project")));
        }

        return providers;
    }

    /// <summary>
/// Lists configured MCP servers.
    /// </summary>
    private async Task ListAsync(string? scope, bool json = false)
    {
        var providers = GetProviders(scope);
        // 单实例贯穿整次 list：避免每个 OAuth server 重复构造 store（构造即 EnsureSchema）。
        var oauthStore = McpOAuthStoreFactory.CreateDefault();

        if (json)
        {
            await WriteJsonAsync(providers);
            return;
        }

        foreach (var (scopeName, provider) in providers)
        {
            var directory = Markup.Escape(GetScopeDirectory(scopeName));
            AnsiConsole.MarkupLine($"[bold blue]{GetScopeDisplayName(scopeName)}[/] [dim]({directory})[/]");

            var servers = await provider.GetServersAsync();
            if (servers.Count == 0)
            {
                AnsiConsole.MarkupLine($"[dim]  {CliStrings.McpListEmpty}[/]");
                if (providers.Count > 1) AnsiConsole.WriteLine();
                continue;
            }

            var table = new Table()
                .AddColumn(CliStrings.McpListFieldName)
                .AddColumn(CliStrings.McpListFieldTransport)
                .AddColumn(CliStrings.McpListFieldEndpoint)
                .AddColumn(CliStrings.McpListFieldAuth)
                .AddColumn(CliStrings.McpListFieldDescription)
                .Border(TableBorder.Rounded);

            foreach (var server in servers)
            {
                var endpoint = server.Transport == "stdio"
                    ? string.Join(
                        " ",
                        new[] { server.Command ?? "" }
                            .Concat(server.Args ?? [])
                            .Where(part => !string.IsNullOrWhiteSpace(part)))
                    : server.Endpoint ?? "";

                var authText = server.Auth == "oauth"
                    ? await GetOAuthAuthLabelAsync(server, oauthStore)
                    : server.Headers is { Count: > 0 }
                        ? CliStrings.McpListAuthHeaders
                        : CliStrings.McpListAuthNone;

                table.AddRow(
                    new Text(server.Enabled == false
                        ? $"{server.Name} {CliStrings.McpListDisabledTag}"
                        : server.Name),
                    new Text(server.Transport),
                    new Text(endpoint),
                    new Text(authText),
                    new Text(server.Description ?? ""));
            }

            AnsiConsole.Write(table);

            if (providers.Count > 1) AnsiConsole.WriteLine();
        }
    }

    /// <summary>
/// Adds an MCP server entry.
    /// </summary>
    private async Task AddAsync(
        string name,
        string transport,
        string? command,
        string? args,
        string? url,
        string? description,
        string[] env,
        string[] headers,
        bool force,
        string? scope,
        string? auth,
        string[] oauthScopes)
    {
        var targetScope = scope ?? "global";
        var provider = new JsonMcpServerProvider(
            targetScope == "project" ? ProjectMcpConfigPath : GlobalMcpConfigPath);

        var transportValue = NormalizeTransport(transport);
        if (transportValue is not ("stdio" or "http"))
        {
            WriteError(CliStrings.Format("McpInvalidTransport", transport));
            return;
        }

        var envDict = ParseKeyValuePairs(env, "--env");
        if (envDict == null) return;
        var headerDict = ParseKeyValuePairs(headers, "--header");
        if (headerDict == null) return;

        if (transportValue == "stdio")
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                WriteError(CliStrings.McpStdioCommandRequired);
                return;
            }

            if (headerDict.Count > 0)
            {
                AnsiConsole.MarkupLine($"[yellow]{CliStrings.McpStdioHeaderIgnored}[/]");
            }
        }
        else if (string.IsNullOrWhiteSpace(url))
        {
            WriteError(CliStrings.McpHttpUrlRequired);
            return;
        }

// OAuth requires the http transport; the only accepted value is "oauth".
        var authValue = NormalizeAuth(auth);
        if (authValue == "invalid")
        {
            WriteError(CliStrings.McpAuthInvalid);
            return;
        }
        if (authValue == "oauth" && transportValue != "http")
        {
            WriteError(CliStrings.McpAuthStdioInvalid);
            return;
        }

// Conflict check: --force overwrites directly; piped/scripted input (no tty) exits with error instead of hanging on an interactive prompt.
        var existing = await provider.GetServerAsync(name);
        if (existing != null && !force)
        {
            if (Console.IsInputRedirected)
            {
                WriteError(CliStrings.Format("McpServerExistsNonInteractiveFormat", Markup.Escape(name)));
                return;
            }

            var overwrite = AnsiConsole.Confirm(
                CliStrings.Format("McpOverwritePromptFormat", Markup.Escape(name)), false);
            if (!overwrite)
            {
                AnsiConsole.MarkupLine($"[yellow]{CliStrings.CommonCancelled}[/]");
                return;
            }
        }

        var config = new McpServerConfig
        {
            Name = name,
            Transport = transportValue,
            Command = transportValue == "stdio" ? command : null,
            Args = transportValue == "stdio" && !string.IsNullOrEmpty(args)
                ? args.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                : null,
            Endpoint = transportValue == "http" ? url : null,
            Headers = transportValue == "http" && headerDict.Count > 0 ? headerDict : null,
            Auth = authValue == "oauth" ? "oauth" : null,
            OauthScopes = authValue == "oauth" && oauthScopes.Length > 0 ? oauthScopes : null,
            Env = envDict.Count > 0 ? envDict : null,
            Description = description
        };

        await provider.AddServerAsync(config);
        var added = CliStrings.Format(
            "McpAddedFormat",
            Markup.Escape(name),
            GetScopeDisplayName(targetScope));
        AnsiConsole.MarkupLine($"[green]?[/] {added}");
    }

    /// <summary>
/// Updates an MCP server entry (partial update; only provided fields are overwritten).
    /// </summary>
    private async Task UpdateAsync(
        string name,
        string? transport,
        string? command,
        string? args,
        string? url,
        string? description,
        string[] env,
        string[] headers,
        bool clearEnv,
        bool clearHeaders,
        bool? enabled,
        string? scope,
        string? auth,
        string[] oauthScopes,
        bool clearAuth)
    {
        var targetScope = scope ?? "global";
        var provider = new JsonMcpServerProvider(
            targetScope == "project" ? ProjectMcpConfigPath : GlobalMcpConfigPath);

        var existing = await provider.GetServerAsync(name);
        if (existing == null)
        {
            WriteError(CliStrings.Format("McpNotFoundFormat", Markup.Escape(name)));
            return;
        }

        var transportValue = existing.Transport;
        if (!string.IsNullOrWhiteSpace(transport))
        {
            transportValue = NormalizeTransport(transport);
            if (transportValue is not ("stdio" or "http"))
            {
                WriteError(CliStrings.Format("McpInvalidTransport", transport));
                return;
            }
        }

// OAuth merge: --clear-auth wins, then explicit --auth, otherwise keep the old value; stdio forbids oauth.
        string? authValue;
        string[]? oauthScopesValue;
        if (clearAuth)
        {
            authValue = null;
            oauthScopesValue = null;
        }
        else if (auth != null)
        {
            authValue = NormalizeAuth(auth);
            if (authValue == "invalid")
            {
                WriteError(CliStrings.McpAuthInvalid);
                return;
            }
            if (authValue == "oauth" && transportValue != "http")
            {
                WriteError(CliStrings.McpAuthStdioInvalid);
                return;
            }
            oauthScopesValue = oauthScopes.Length > 0 ? oauthScopes : existing.OauthScopes;
        }
        else
        {
            authValue = existing.Auth;
            oauthScopesValue = oauthScopes.Length > 0 ? oauthScopes : existing.OauthScopes;
        }

// Post-merge matrix validation: covers the "keep old auth but switch transport to stdio" path.
        var mergedValidation = McpOAuthValidation.Validate(new McpServerConfig
        {
            Name = name,
            Transport = transportValue,
            Auth = authValue,
        });
        if (mergedValidation is not null)
        {
            WriteError(CliStrings.McpAuthStdioInvalid);
            return;
        }

        var envValue = existing.Env is null ? null : new Dictionary<string, string>(existing.Env);
        if (clearEnv)
        {
            envValue = null;
        }
        else if (env.Length > 0)
        {
            var parsed = ParseKeyValuePairs(env, "--env");
            if (parsed == null) return;
            envValue ??= new Dictionary<string, string>();
            foreach (var (key, value) in parsed) envValue[key] = value;
        }

        var headerValue = existing.Headers is null ? null : new Dictionary<string, string>(existing.Headers);
        if (clearHeaders)
        {
            headerValue = null;
        }
        else if (headers.Length > 0)
        {
            var parsed = ParseKeyValuePairs(headers, "--header");
            if (parsed == null) return;
            headerValue ??= new Dictionary<string, string>();
            foreach (var (key, value) in parsed) headerValue[key] = value;
        }

        if (transportValue == "stdio" && headerValue is { Count: > 0 })
        {
            AnsiConsole.MarkupLine($"[yellow]{CliStrings.McpStdioHeaderIgnored}[/]");
            headerValue = null;
        }

        var config = existing with
        {
            Transport = transportValue,
            Command = command ?? existing.Command,
            Args = args != null
                ? args.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                : existing.Args,
            Endpoint = url ?? existing.Endpoint,
            Description = description ?? existing.Description,
            Env = envValue,
            Headers = transportValue == "http" ? headerValue : null,
            Auth = authValue,
            OauthScopes = authValue == "oauth" ? oauthScopesValue : null,
            Enabled = enabled ?? existing.Enabled
        };

        await provider.AddServerAsync(config);

        var message = CliStrings.Format(
            "McpUpdatedFormat",
            Markup.Escape(name),
            GetScopeDisplayName(targetScope));
        AnsiConsole.MarkupLine($"[green]?[/] {message}");
    }

    /// <summary>
/// Reports an error: human-readable output by default; JSON mode routes a structured error object to stderr.
    /// </summary>
    /// <summary>
/// Sets a non-zero exit code so piped/scripted callers can detect failure.
    /// </summary>
    private static void WriteError(string message, bool json = false)
    {
        Environment.ExitCode = 1;
        if (json)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = false, error = message }));
        }
        else
        {
            AnsiConsole.MarkupLine($"[red]{CliStrings.ErrorPrefix}: {message}[/]");
        }
    }

/// <summary>mcp list OAuth status label: shows expiry when a token exists, otherwise prompts login.</summary>
    private static async Task<string> GetOAuthAuthLabelAsync(McpServerConfig config, IMcpOAuthCredentialStore oauthStore)
    {
        var identity = McpOAuthValidation.CreateIdentity(config);
        var status = await oauthStore.GetTokenStatusAsync(identity);
        if (!status.HasToken) return CliStrings.McpListAuthOAuthNoToken;
        if (status.ValidUntil is not { } until) return "oauth";
        return CliStrings.Format("McpListAuthOAuthValidFormat", until.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
    }

/// <summary>Normalizes auth input: null/empty = no auth, "oauth" = OAuth, anything else = "invalid" for the caller to report.</summary>
    private static string? NormalizeAuth(string? auth)
    {
        if (string.IsNullOrWhiteSpace(auth)) return null;
        var value = auth.Trim().ToLowerInvariant();
        return value is "oauth" or "none" or "" ? (value == "oauth" ? "oauth" : null) : "invalid";
    }

    private static string NormalizeTransport(string transport) => transport.ToLowerInvariant() switch
    {
        "sse" => "http",
        "http" => "http",
        "stdio" => "stdio",
        _ => transport.ToLowerInvariant()
    };

    /// <summary>
/// Parses KEY=VALUE option pairs; malformed input reports an error and returns null.
    /// </summary>
    private static Dictionary<string, string>? ParseKeyValuePairs(string[] pairs, string optionName)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in pairs)
        {
            var index = pair.IndexOf('=');
            if (index <= 0)
            {
                WriteError(CliStrings.Format("McpInvalidKeyValuePairFormat", optionName, Markup.Escape(pair)));
                return null;
            }

            result[pair[..index]] = pair[(index + 1)..];
        }

        return result;
    }

    /// <summary>
/// OAuth authorization entry: locate config, validate auth=oauth, run the flow until the tools list succeeds.
    /// </summary>
    private async Task LoginAsync(string name, string? scope, int timeoutSeconds, bool json)
    {
        var providers = GetProviders(scope);
        McpServerConfig? config = null;
        foreach (var (_, provider) in providers)
        {
            var candidate = await provider.GetServerAsync(name);
            if (candidate is null) continue;
            config = candidate;
            break;
        }

        if (config is null)
        {
            WriteError(CliStrings.Format("McpNotFoundFormat", Markup.Escape(name)), json);
            return;
        }
// Strict validation: non-oauth, unknown auth values and stdio+oauth are all rejected - no silent fallback, no fake success.
        var validationError = McpOAuthValidation.Validate(config);
        if (validationError is not null)
        {
            WriteError(CliStrings.Format("McpLoginFailedFormat", Markup.Escape(name), Markup.Escape(validationError)), json);
            return;
        }

        if (!json)
        {
            AnsiConsole.MarkupLine(CliStrings.Format("McpLoginStartingFormat", Markup.Escape(name)));
        }
        var oauthStore = McpOAuthStoreFactory.CreateDefault();
        await using var pool = new SimpleMcpConnectionPool(oauthStore, oauthStore);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));

        try
        {
            var tools = await pool.ListToolsAsync(config, cts.Token);
            if (json)
            {
                WriteSimpleJsonResult(true, name);
            }
            else
            {
                AnsiConsole.MarkupLine($"[green]?[/] " + CliStrings.Format(
                    "McpLoginSuccessFormat", Markup.Escape(name), tools.Count));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            WriteError(CliStrings.Format("McpLoginFailedFormat", Markup.Escape(name), Markup.Escape(ex.Message)), json);
        }
        catch (OperationCanceledException)
        {
            WriteError(CliStrings.Format("McpLoginFailedFormat", Markup.Escape(name), "timeout"), json);
        }
    }

/// <summary>Clears local tokens; keeps oauth-meta (DCR client/port reuse); no server-side revoke.</summary>
    private async Task LogoutAsync(string name, string? scope, bool json)
    {
        var providers = GetProviders(scope);
        foreach (var (_, provider) in providers)
        {
            var config = await provider.GetServerAsync(name);
            if (config is null) continue;

            var validationError = McpOAuthValidation.Validate(config);
            if (validationError is not null)
            {
                WriteError(CliStrings.Format("McpNotOAuth", Markup.Escape(name)), json);
                return;
            }

            var oauthStore = McpOAuthStoreFactory.CreateDefault();
            var cleared = await oauthStore.ClearTokensAsync(McpOAuthValidation.CreateIdentity(config));
            if (json)
            {
                WriteSimpleJsonResult(true, name);
            }
            else if (cleared)
            {
                AnsiConsole.MarkupLine($"[green]?[/] " +
                    CliStrings.Format("McpLogoutSuccessFormat", Markup.Escape(name)));
            }
            else
            {
                AnsiConsole.MarkupLine($"[yellow]{CliStrings.Format("McpLogoutNoTokenFormat", Markup.Escape(name))}[/]");
            }
            return;
        }

        WriteError(CliStrings.Format("McpNotFoundFormat", Markup.Escape(name)), json);
    }

    /// <summary>
/// Removes an MCP server entry.
    /// </summary>
    private async Task RemoveAsync(string name, string? scope)
    {
        var providers = GetProviders(scope);
        var removed = false;

        foreach (var (scopeName, provider) in providers)
        {
            var existing = await provider.GetServerAsync(name);
            if (existing == null) continue;

            await provider.RemoveServerAsync(name);
            var message = CliStrings.Format(
                "McpRemovedFormat",
                GetScopeDisplayName(scopeName),
                Markup.Escape(name));
            AnsiConsole.MarkupLine($"[green]?[/] {message}");
            removed = true;
        }

        if (!removed)
        {
            WriteError(CliStrings.Format("McpNotFoundFormat", Markup.Escape(name)));
        }
    }

    /// <summary>
/// Tests MCP server connectivity: initialize handshake with its own budget (~8s), then tools/list when authorized.
    /// </summary>
    private async Task TestAsync(string name, string? scope, int timeoutSeconds, bool json)
    {
        if (timeoutSeconds <= 0)
        {
            WriteError(CliStrings.McpTestTimeoutInvalid);
            return;
        }

// Scope resolution: explicit scope wins; when both scopes are probed, project first - consistent with "nearest wins" backend semantics.
        var providers = GetProviders(scope);
        if (scope == null)
        {
            providers = providers
                .OrderByDescending(p => p.Scope.Equals("project", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        McpServerConfig? config = null;
        var foundScope = "";
        foreach (var (scopeName, provider) in providers)
        {
            var server = await provider.GetServerAsync(name);
            if (server == null) continue;
            config = server;
            foundScope = scopeName;
            break;
        }

        if (config == null)
        {
            WriteError(CliStrings.Format("McpNotFoundFormat", Markup.Escape(name)));
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var oauthStore = McpOAuthStoreFactory.CreateDefault();
            await using var pool = new SimpleMcpConnectionPool(oauthStore, oauthStore);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            var connection = await pool.GetConnectionAsync(config, cts.Token);
            stopwatch.Stop();

            var capabilities = ReadCapabilityDomains(connection);

            if (json)
            {
                var payload = new McpTestResultJson(
                    config.Name,
                    foundScope.ToLowerInvariant(),
                    config.Transport,
                    capabilities,
                    "connected",
                    (int)stopwatch.ElapsedMilliseconds);
                Console.Out.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }));
                return;
            }

            AnsiConsole.MarkupLine($"[green]?[/] {CliStrings.Format("McpTestOkFormat", Markup.Escape(name), GetScopeDisplayName(foundScope))}");
            AnsiConsole.MarkupLine(CliStrings.Format("McpTestCapabilitiesFormat", capabilities.Count == 0 ? "-" : string.Join(", ", capabilities)));
        }
        catch (OperationCanceledException)
        {
            WriteError(CliStrings.Format("McpTestTimeoutFormat", Markup.Escape(name), timeoutSeconds));
        }
        catch (Exception ex)
        {
            WriteError(CliStrings.Format("McpTestFailedFormat", Markup.Escape(name), Markup.Escape(ex.Message)));
        }
    }

/// <summary>Reads server capability domains (tools/resources/prompts/logging/completions).</summary>
    private static IReadOnlyList<string> ReadCapabilityDomains(McpClient connection)
    {
        var domains = new List<string>();
        var caps = connection.ServerCapabilities;
        if (caps == null) return domains;
        if (caps.Tools != null) domains.Add("tools");
        if (caps.Resources != null) domains.Add("resources");
        if (caps.Prompts != null) domains.Add("prompts");
        if (caps.Logging != null) domains.Add("logging");
        if (caps.Completions != null) domains.Add("completions");
        return domains;
    }

    private static string GetScopeDisplayName(string scope)
    {
        return scope.Equals("project", StringComparison.OrdinalIgnoreCase)
            ? CliStrings.ScopeProject
            : CliStrings.ScopeGlobal;
    }

    private static string GetScopeDirectory(string scope)
    {
        var configPath = scope.Equals("project", StringComparison.OrdinalIgnoreCase)
            ? ProjectMcpConfigPath
            : GlobalMcpConfigPath;

        return Path.GetDirectoryName(configPath) ?? configPath;
    }

    /// <summary>
/// Serializes list output as JSON with scope-grouped sections.
    /// </summary>
    private static async Task WriteJsonAsync(List<(string Scope, JsonMcpServerProvider Provider)> providers)
    {
        var sections = new List<McpScopeJson>();

        foreach (var (scopeName, provider) in providers)
        {
            var servers = await provider.GetServersAsync();
            sections.Add(new McpScopeJson(
                scopeName.ToLowerInvariant(),
                GetScopeDirectory(scopeName),
                servers.Select(ToServerJsonItem).ToList()));
        }

        Console.Out.WriteLine(
            JsonSerializer.Serialize(sections, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
    }

    /// <summary>
/// Projects McpServerConfig to its JSON shape (Env/Headers pass through verbatim; redaction stays with the result pipeline/UI).
    /// </summary>
    public static McpServerJsonItem ToServerJsonItem(McpServerConfig server) => new(
        server.Name,
        server.Description,
        server.Transport,
        server.Command,
        server.Args,
        server.Env,
        server.Endpoint,
        server.Headers,
        server.Enabled ?? true,
        server.Auth,
        server.OauthScopes);

    private static void WriteSimpleJsonResult(bool ok, string name)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { ok, server = name }));
    }
}

/// <summary>
/// Scope section of the mcp list --json output.
/// </summary>
public sealed record McpScopeJson(string Scope, string Path, IReadOnlyList<McpServerJsonItem> Servers);

/// <summary>
/// Server item contract of the mcp list --json output.
/// </summary>
public sealed record McpServerJsonItem(
    string Name,
    string? Description,
    string Transport,
    string? Command,
    string[]? Args,
    IReadOnlyDictionary<string, string>? Env,
    string? Endpoint,
    IReadOnlyDictionary<string, string>? Headers,
    bool Enabled = true,
    string? Auth = null,
    string[]? OauthScopes = null);

/// <summary>
/// mcp test --json contract: initialize state, exit codes and stderr handling (design section 8.2).
/// </summary>
public sealed record McpTestResultJson(
    string Name,
    string Scope,
    string Transport,
    IReadOnlyList<string> Capabilities,
    string State,
    int ElapsedMs);
