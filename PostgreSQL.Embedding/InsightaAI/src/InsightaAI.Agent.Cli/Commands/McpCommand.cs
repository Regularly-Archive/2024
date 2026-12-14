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
    private readonly string _globalConfigPath;
    private readonly string _projectConfigPath;

    /// <summary>
    /// Test seam: supply a throwaway credential store (e.g. SQLite on a temp file) so
    /// command behaviour tests never touch the real ~/.insighta/insighta.db.
    /// </summary>
    internal Func<IMcpOAuthCredentialStore>? OAuthStoreFactoryOverride { get; set; }

    public McpCommand()
        : this(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agents", "mcp.json"),
            Path.Combine(Directory.GetCurrentDirectory(), ".agents", "mcp.json"))
    {
    }

    internal McpCommand(string globalConfigPath, string projectConfigPath)
    {
        _globalConfigPath = globalConfigPath;
        _projectConfigPath = projectConfigPath;
    }

    private IMcpOAuthCredentialStore ResolveOAuthStore()
        => OAuthStoreFactoryOverride?.Invoke() ?? McpOAuthStoreFactory.CreateDefault();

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
        var updateOauthScopesOption = new Option<string[]>("--oauth-scopes", () => Array.Empty<string>(), CliStrings.McpOauthScopesOptionDescription);
        updateOauthScopesOption.AllowMultipleArgumentsPerToken = true;
        var updateClearOauthScopesOption = new Option<bool>("--clear-oauth-scopes", CliStrings.McpClearOauthScopesOptionDescription);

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
        updateCommand.AddOption(updateOauthScopesOption);
        updateCommand.AddOption(updateClearOauthScopesOption);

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
                parse.GetValueForOption(updateOauthScopesOption) ?? [],
                parse.GetValueForOption(updateClearOauthScopesOption));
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
    private List<(string Scope, JsonMcpServerProvider Provider)> GetProviders(string? scope)
    {
        var providers = new List<(string, JsonMcpServerProvider)>();

        if (scope == null || scope == "global")
        {
            providers.Add(("Global", new JsonMcpServerProvider(_globalConfigPath, "global")));
        }

        if (scope == null || scope == "project")
        {
            providers.Add(("Project", new JsonMcpServerProvider(_projectConfigPath, "project")));
        }

        // Nearest wins: an unqualified --scope must resolve the project entry first, matching
        // McpRegistry's runtime precedence. list/test/login/logout/remove all share this order.
        return scope is null
            ? providers.OrderByDescending(p => p.Item1.Equals("Project", StringComparison.OrdinalIgnoreCase)).ToList()
            : providers;
    }

    /// <summary>Resolves a server plus the scope it came from, using the unified nearest-first order.</summary>
    private async Task<(string Scope, McpServerConfig Config)?> ResolveServerWithScopeAsync(string name, string? scope)
    {
        foreach (var (scopeName, provider) in GetProviders(scope))
        {
            var config = await provider.GetServerAsync(name);
            if (config is not null)
            {
                return (scopeName, config);
            }
        }

        return null;
    }

    /// <summary>
    /// Lists configured MCP servers.
    /// </summary>
    private async Task ListAsync(string? scope, bool json = false)
    {
        var providers = GetProviders(scope);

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

                // Auth 列按三态语义显示（mcp-oauth-auth-design.md §7.4）：oauth/headers 显示配置原值，
                // auth 缺省的 HTTP server 显示 auto（自动协商是缺省能力），其余（stdio）显示 -。
                // 不查询 token 运行时状态：过期/可刷新是凭据库细节，list 是配置视图，额外开库只为一列提示不值得。
                var authText = ResolveAuthDisplay(server) ?? CliStrings.McpListAuthNone;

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
        string[] oauthScopes)
    {
        var targetScope = scope ?? "global";
        var provider = new JsonMcpServerProvider(
            targetScope == "project" ? _projectConfigPath : _globalConfigPath);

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

        // OAuth 协商是 HTTP 服务器的缺省行为（mcp-oauth-auth-design.md §7.1，auth 字段已移除）；
        // oauthScopes 是唯一残留的认证配置，仅对 http 有意义。
        if (transportValue != "http" && oauthScopes.Length > 0)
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
            OauthScopes = transportValue == "http" && oauthScopes.Length > 0 ? oauthScopes : null,
            Env = envDict.Count > 0 ? envDict : null,
            Description = description
        };

        await provider.AddServerAsync(config);
        var added = CliStrings.Format(
            "McpAddedFormat",
            Markup.Escape(name),
            GetScopeDisplayName(targetScope));
        AnsiConsole.MarkupLine($"[green]✓[/] {added}");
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
        string[] oauthScopes,
        bool clearOauthScopes)
    {
        var targetScope = scope ?? "global";
        var provider = new JsonMcpServerProvider(
            targetScope == "project" ? _projectConfigPath : _globalConfigPath);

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

        // Transport 参数族整体一致性（2026-12-14 元培拍板）：切换 transport 时对方形态的专属字段
        // 自动清空，新形态的必备参数缺失则报错——不允许残缺配置（无 command 的 stdio /
        // 无 endpoint 的 http）落盘。http 形态 = endpoint/headers/oauthScopes；stdio 形态 = command/args/env。
        var transportChanged = !string.Equals(transportValue, existing.Transport, StringComparison.Ordinal);
        if (transportChanged)
        {
            var missingRequirement = transportValue == "stdio"
                ? string.IsNullOrWhiteSpace(command) ? CliStrings.McpStdioCommandRequired : null
                : string.IsNullOrWhiteSpace(url) ? CliStrings.McpHttpUrlRequired : null;
            if (missingRequirement is not null)
            {
                WriteError(missingRequirement);
                return;
            }

            var clearedFields = transportValue == "stdio"
                ? CliStrings.McpSwitchedToStdioCleared
                : CliStrings.McpSwitchedToHttpCleared;
            AnsiConsole.MarkupLine($"[yellow]{clearedFields}[/]");
        }

        // 显式给的 --oauth-scopes 只对 http 有意义（对齐 add：stdio + scopes 直接报错）。
        if (transportValue != "http" && oauthScopes.Length > 0)
        {
            WriteError(CliStrings.McpAuthStdioInvalid);
            return;
        }

        // Scopes merge：--clear-oauth-scopes 优先（对齐 clear-env 先例：clear 时显式 --oauth-scopes 被忽略），
        // 否则显式 --oauth-scopes 覆盖，再否则保留旧值；stdio 下清空（含切换场景的旧值残留）。
        string[]? oauthScopesValue;
        if (transportValue != "http")
        {
            oauthScopesValue = null;
            if (existing.OauthScopes is { Length: > 0 } && !transportChanged)
            {
                AnsiConsole.MarkupLine($"[yellow]{CliStrings.McpStdioScopesIgnored}[/]");
            }
        }
        else if (clearOauthScopes)
        {
            oauthScopesValue = null;
        }
        else
        {
            oauthScopesValue = oauthScopes.Length > 0 ? oauthScopes : existing.OauthScopes;
        }

        // Post-merge matrix validation: covers the "keep old scopes but switch transport to stdio" path.
        var mergedValidation = McpOAuthValidation.Validate(new McpServerConfig
        {
            Name = name,
            Transport = transportValue,
            OauthScopes = oauthScopesValue,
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
            // 对方形态专属字段随 transport 清空（提示见 transportChanged 分支）：
            // stdio 形态 = command/args/env；http 形态 = endpoint/headers/oauthScopes。
            Command = transportValue == "stdio" ? (command ?? existing.Command) : null,
            Args = transportValue == "stdio"
                ? (args != null
                    ? args.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    : existing.Args)
                : null,
            Endpoint = transportValue == "http" ? (url ?? existing.Endpoint) : null,
            Description = description ?? existing.Description,
            Env = transportValue == "http" && transportChanged ? null : envValue,
            Headers = transportValue == "http" ? headerValue : null,
            OauthScopes = oauthScopesValue,
            Enabled = enabled ?? existing.Enabled
        };

        await provider.AddServerAsync(config);

        var message = CliStrings.Format(
            "McpUpdatedFormat",
            Markup.Escape(name),
            GetScopeDisplayName(targetScope));
        AnsiConsole.MarkupLine($"[green]✓[/] {message}");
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
    /// Test seam: replaces the real authorize-and-list-tools step so login/logout behaviour can be
    /// asserted without a browser, network or credential database.
    /// </summary>
    internal Func<McpServerConfig, CancellationToken, Task<IList<McpClientTool>>>? LoginFlowOverride { get; set; }

    private Task<IList<McpClientTool>> LoginCoreAsync(McpServerConfig config, CancellationToken cancellationToken)
    {
        if (LoginFlowOverride is not null)
        {
            return LoginFlowOverride(config, cancellationToken);
        }

        var oauthStore = ResolveOAuthStore();
        var pool = new SimpleMcpConnectionPool(oauthStore, oauthStore);
        return ListToolsAndDisposeAsync(pool, config, cancellationToken);
    }

    private static async Task<IList<McpClientTool>> ListToolsAndDisposeAsync(
        SimpleMcpConnectionPool pool,
        McpServerConfig config,
        CancellationToken cancellationToken)
    {
        await using (pool)
        {
            return await pool.ListToolsAsync(config, cancellationToken);
        }
    }

    /// <summary>
    /// OAuth authorization entry: locate config, require OAuth-capable (auto or auth=oauth), then run the flow until tools/list succeeds.
    /// </summary>
    private async Task LoginAsync(string name, string? scope, int timeoutSeconds, bool json)
    {
        var resolved = await ResolveServerWithScopeAsync(name, scope);
        if (resolved is null)
        {
            WriteError(CliStrings.Format("McpNotFoundFormat", Markup.Escape(name)), json);
            return;
        }

        var config = resolved.Value.Config;

        // Two separate gates: IsOAuthCapable answers "would this server ever run an OAuth flow"
        // (auto servers are loginable; static/stdio are not), Validate answers "is the transport
        // x auth combination legal". Reusing Validate alone would treat stdio servers as
        // loginable and fake success. (auto semantics: mcp-oauth-auth-design.md §7.4)
        if (!McpOAuthValidation.IsOAuthCapable(config))
        {
            WriteError(CliStrings.Format("McpNotOAuth", Markup.Escape(name)), json);
            return;
        }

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
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));

        try
        {
            var tools = await LoginCoreAsync(config, cts.Token);
            if (json)
            {
                WriteSimpleJsonResult(true, name);
            }
            else
            {
                AnsiConsole.MarkupLine($"[green]✓[/] " + CliStrings.Format(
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
        var resolved = await ResolveServerWithScopeAsync(name, scope);
        if (resolved is null)
        {
            WriteError(CliStrings.Format("McpNotFoundFormat", Markup.Escape(name)), json);
            return;
        }

        var config = resolved.Value.Config;
        if (!McpOAuthValidation.IsOAuthCapable(config))
        {
            WriteError(CliStrings.Format("McpNotOAuth", Markup.Escape(name)), json);
            return;
        }

        var oauthStore = ResolveOAuthStore();
        var cleared = await oauthStore.ClearTokensAsync(McpOAuthValidation.CreateIdentity(config));
        if (json)
        {
            WriteSimpleJsonResult(true, name);
        }
        else if (cleared)
        {
            AnsiConsole.MarkupLine($"[green]✓[/] " +
                CliStrings.Format("McpLogoutSuccessFormat", Markup.Escape(name)));
        }
        else
        {
            AnsiConsole.MarkupLine($"[yellow]{CliStrings.Format("McpLogoutNoTokenFormat", Markup.Escape(name))}[/]");
        }
    }

    /// <summary>
    /// Removes an MCP server entry.
    /// </summary>
    private async Task RemoveAsync(string name, string? scope)
    {
        var providers = GetProviders(scope);
        var removed = false;
        IMcpOAuthCredentialStore? oauthStore = null;

        foreach (var (scopeName, provider) in providers)
        {
            var existing = await provider.GetServerAsync(name);
            if (existing == null) continue;

            // 配置即将消失：按身份键整行删除（token + 端口 + DCR client_secret）。
            // 只清 token 会把 client_secret 留成无主凭据；删除后 logout 也再无从派生身份键。
            // 判据比 logout（仅 IsOAuthCapable）多一道 Validate null：remove 必须以完整配置派生精确身份键
            // 才动手清凭据；logout 无此要求——stdio+oauth 残缺组合仍按同一身份算法清除，
            // 语义无害。两处判据差异是有意为之，勿「统一」（防分叉注释）。
            if (McpOAuthValidation.IsOAuthCapable(existing) && McpOAuthValidation.Validate(existing) is null)
            {
                // 循环内懒构造并复用：无 OAuth server 不开库，多 scope 同时命中只建一次。
                oauthStore ??= ResolveOAuthStore();
                await oauthStore.DeleteCredentialAsync(McpOAuthValidation.CreateIdentity(existing));
            }

            await provider.RemoveServerAsync(name);
            var message = CliStrings.Format(
                "McpRemovedFormat",
                GetScopeDisplayName(scopeName),
                Markup.Escape(name));
            AnsiConsole.MarkupLine($"[green]✓[/] {message}");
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
            if (json)
            {
                WriteTestFailureJson(name, scope, CliStrings.McpTestTimeoutInvalid);
            }
            else
            {
                WriteError(CliStrings.McpTestTimeoutInvalid);
            }
            return;
        }

        var resolved = await ResolveServerWithScopeAsync(name, scope);
        if (resolved is null)
        {
            // JSON 路径不走 Markup.Escape（那是 AnsiConsole 转义，不进数据）。
            if (json)
            {
                WriteTestFailureJson(name, scope, CliStrings.Format("McpNotFoundFormat", name));
            }
            else
            {
                WriteError(CliStrings.Format("McpNotFoundFormat", Markup.Escape(name)));
            }
            return;
        }

        var (foundScope, config) = resolved.Value;

        // pool 提到 try 外：失败 catch 需要读取 401 探测记录（TryGetInitialAuthFailure）。
        // 非 OAuth-capable 服务器（stdio / 纯静态）不需要凭据库：避免只为一次握手就打开 insighta.db 并写 WAL。
        // ResolveOAuthStore 失败（sqlite 打不开/文件锁等）也要走失败契约，不裸抛（pi review 2026-12-14 M3）。
        SimpleMcpConnectionPool pool;
        try
        {
            var oauthStore = McpOAuthValidation.IsOAuthCapable(config) ? ResolveOAuthStore() : null;
            pool = oauthStore is null
                ? new SimpleMcpConnectionPool()
                : new SimpleMcpConnectionPool(oauthStore, oauthStore);
        }
        catch (Exception ex)
        {
            if (json)
            {
                WriteTestFailureJson(name, scope, ex.Message);
            }
            else
            {
                WriteError(CliStrings.Format("McpTestFailedFormat", Markup.Escape(name), Markup.Escape(ex.Message)));
            }
            return;
        }

        await using (pool)
        {
            var stopwatch = Stopwatch.StartNew();
            string state;
            var message = string.Empty;
            IReadOnlyList<string> capabilities = [];
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
                var connection = await pool.GetConnectionAsync(config, cts.Token);
                stopwatch.Stop();

                capabilities = ReadCapabilityDomains(connection);
                state = "connected";
            }
            catch (OperationCanceledException)
            {
                stopwatch.Stop();
                state = "timeout";
                // JSON message 不走 Markup.Escape（数据通道，非 AnsiConsole 渲染）——pi review M1。
                message = json
                    ? CliStrings.Format("McpTestTimeoutFormat", name, timeoutSeconds)
                    : CliStrings.Format("McpTestTimeoutFormat", Markup.Escape(name), timeoutSeconds);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                state = "failed";
                // auto 协商的发现链失败（如 WAF 对 /.well-known 的 403）会遮蔽原始 401；
                // 捕获到时把服务器关于认证失败的原始答复拼回 message（元培拍板 2026-12-14）。
                // 格式串与 McpAuthProbe.Initial401MessageFormat 单点共享（pi review M5）。
                message = pool.TryGetInitialAuthFailure(config, out var initial401)
                    ? string.Format(McpAuthProbe.Initial401MessageFormat, initial401, ex.Message)
                    : ex.Message;
            }

            if (json)
            {
                var payload = state == "connected"
                    ? new McpTestResultJson(
                        config.Name, foundScope.ToLowerInvariant(), config.Transport, capabilities, state,
                        (int)stopwatch.ElapsedMilliseconds)
                    : new McpTestResultJson(
                        config.Name, foundScope.ToLowerInvariant(), config.Transport, capabilities, state,
                        (int)stopwatch.ElapsedMilliseconds, message);
                WriteTestJson(payload);
                return;
            }

            if (state == "connected")
            {
                AnsiConsole.MarkupLine($"[green]✓[/] {CliStrings.Format("McpTestOkFormat", Markup.Escape(name), GetScopeDisplayName(foundScope))}");
                AnsiConsole.MarkupLine(CliStrings.Format("McpTestCapabilitiesFormat", capabilities.Count == 0 ? "-" : string.Join(", ", capabilities)));
                return;
            }

            WriteError(state == "timeout"
                ? CliStrings.Format("McpTestTimeoutFormat", Markup.Escape(name), timeoutSeconds)
                : CliStrings.Format("McpTestFailedFormat", Markup.Escape(name), Markup.Escape(message)));
        }
    }

    /// <summary>mcp test --json 序列化选项（camelCase + indented，契约 §8.4）。</summary>
    private static readonly JsonSerializerOptions TestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>mcp test --json 统一输出（成功与失败同 schema）；state 非 connected 时置 exit 1。</summary>
    private static void WriteTestJson(McpTestResultJson payload)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(payload, TestJsonOptions));
        if (!string.Equals(payload.State, "connected", StringComparison.Ordinal))
        {
            Environment.ExitCode = 1;
        }
    }

    /// <summary>
    /// 前置校验失败（server 未命中 / --timeout 非法）的 --json 输出：transport 未知填 "unknown"
    /// （desktop 投影兜底归 stdio）；scope 用显式传入值（未命中场景双 scope 都找不到）。
    /// </summary>
    private static void WriteTestFailureJson(string name, string? scope, string message)
    {
        WriteTestJson(new McpTestResultJson(
            name,
            string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase) ? "project" : "global",
            "unknown",
            [],
            "failed",
            0,
            message));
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

    private string GetScopeDirectory(string scope)
    {
        var configPath = scope.Equals("project", StringComparison.OrdinalIgnoreCase)
            ? _projectConfigPath
            : _globalConfigPath;

        return Path.GetDirectoryName(configPath) ?? configPath;
    }

    /// <summary>
    /// Serializes list output as JSON with scope-grouped sections.
    /// </summary>
    private async Task WriteJsonAsync(List<(string Scope, JsonMcpServerProvider Provider)> providers)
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
    /// Auth display value shared by the list table and the JSON projection (mcp-oauth-auth-design.md §7.4):
    /// "auto" for HTTP servers (OAuth negotiation is the unconditional default capability since the auth
    /// field was removed), null for stdio. Configuration view only — token state lives in <c>mcp test</c>.
    /// </summary>
    public static string? ResolveAuthDisplay(McpServerConfig server)
    {
        var isHttp = string.Equals(server.Transport, "http", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(server.Transport, "sse", StringComparison.OrdinalIgnoreCase);
        return isHttp ? "auto" : null;
    }

    /// <summary>
    /// Projects McpServerConfig to its JSON shape (Env/Headers pass through verbatim; redaction stays with the result pipeline/UI).
    /// auth 字段已移除（auto 协商缺省，mcp-oauth-auth-design.md §7.1），不再出现在 JSON 契约中。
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
/// auth 字段已随 auto 协商移除（mcp-oauth-auth-design.md §7.1）：desktop 按缺少该字段处理，
/// 认证形态可由 ResolveAuthDisplay 同款规则（http = auto）推导。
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
    string[]? OauthScopes = null);

/// <summary>
/// mcp test --json contract: initialize state, exit codes and stderr handling (design section 8.2).
/// 失败与成功共用同一 schema（对齐 config model test 先例）：state 三态
/// connected / timeout / failed；失败时 <paramref name="message"/> 承载错误原文
/// （auto 协商路径含原始 401 响应体，见 SimpleMcpConnectionPool.TryGetInitialAuthFailure），
/// capabilities 为空数组；exit code 1。
/// </summary>
public sealed record McpTestResultJson(
    string Name,
    string Scope,
    string Transport,
    IReadOnlyList<string> Capabilities,
    string State,
    int ElapsedMs,
    string Message = "");
