using System.CommandLine;
using System.Text.Encodings.Web;
using System.Text.Json;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.Local;
using Spectre.Console;

namespace InsightaAI.Agent.Cli.Commands;

/// <summary>
/// mcp 命令 - 管理 MCP 服务器配置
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
    /// 创建命令对象
    /// </summary>
    public Command Create()
    {
        var command = new Command("mcp", CliStrings.McpDescription);

        // list 子命令
        var listCommand = new Command("list", CliStrings.McpListDescription);
        var listScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescription);
        var listJsonOption = new Option<bool>("--json", CliStrings.CommonJsonOptionDescription);
        listCommand.AddOption(listScopeOption);
        listCommand.AddOption(listJsonOption);
        listCommand.SetHandler((scope, json) => ListAsync(scope, json), listScopeOption, listJsonOption);

        // add 子命令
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
        addCommand.SetHandler(async ctx =>
        {
            var parse = ctx.ParseResult;
            await AddAsync(
                parse.GetValueForArgument(nameArgument),
                parse.GetValueForOption(transportOption),
                parse.GetValueForOption(commandOption),
                parse.GetValueForOption(argsOption),
                parse.GetValueForOption(urlOption),
                parse.GetValueForOption(descriptionOption),
                parse.GetValueForOption(envOption) ?? [],
                parse.GetValueForOption(headerOption) ?? [],
                parse.GetValueForOption(forceOption),
                parse.GetValueForOption(addScopeOption));
            if (Environment.ExitCode != 0) ctx.ExitCode = Environment.ExitCode;
        });

        // remove 子命令
        var removeCommand = new Command("remove", CliStrings.McpRemoveDescription);
        var removeNameArgument = new Argument<string>("name", CliStrings.McpNameArgumentDescription);
        var removeScopeOption = new Option<string?>("--scope", CliStrings.ScopeOptionDescription);
        removeCommand.AddArgument(removeNameArgument);
        removeCommand.AddOption(removeScopeOption);
        removeCommand.SetHandler((name, scope) => RemoveAsync(name, scope), removeNameArgument, removeScopeOption);

        // update 子命令（部分更新：仅覆盖显式传入的字段）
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
                parse.GetValueForOption(updateScopeOption));
            if (Environment.ExitCode != 0) ctx.ExitCode = Environment.ExitCode;
        });

        command.AddCommand(listCommand);
        command.AddCommand(addCommand);
        command.AddCommand(updateCommand);
        command.AddCommand(removeCommand);

        return command;
    }

    /// <summary>
    /// 获取提供者实例
    /// </summary>
    private static List<(string Scope, JsonMcpServerProvider Provider)> GetProviders(string? scope)
    {
        var providers = new List<(string, JsonMcpServerProvider)>();

        if (scope == null || scope == "global")
        {
            providers.Add(("Global", new JsonMcpServerProvider(GlobalMcpConfigPath)));
        }

        if (scope == null || scope == "project")
        {
            providers.Add(("Project", new JsonMcpServerProvider(ProjectMcpConfigPath)));
        }

        return providers;
    }

    /// <summary>
    /// 列出所有 MCP 服务器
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

                table.AddRow(
                    new Text(server.Enabled == false
                        ? $"{server.Name} {CliStrings.McpListDisabledTag}"
                        : server.Name),
                    new Text(server.Transport),
                    new Text(endpoint),
                    new Text(server.Description ?? ""));
            }

            AnsiConsole.Write(table);

            if (providers.Count > 1) AnsiConsole.WriteLine();
        }
    }

    /// <summary>
    /// 添加 MCP 服务器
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
        string? scope)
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

        // 检查是否已存在：--force 直接覆盖；管道/脚本环境（无交互 stdin）报错退出；交互终端询问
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
    /// 更新 MCP 服务器（部分更新：仅覆盖显式传入的字段）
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
        string? scope)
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
    /// 传输方式归一：sse 是 http 的历史别名；未知值原样返回（由调用方校验报错）
    /// </summary>
    /// <summary>
    /// 输出错误并标记非零退出码（供脚本/桌面侧判断命令成败）
    /// </summary>
    private static void WriteError(string message)
    {
        Environment.ExitCode = 1;
        AnsiConsole.MarkupLine($"[red]{CliStrings.ErrorPrefix}: {message}[/]");
    }

    private static string NormalizeTransport(string transport) => transport.ToLowerInvariant() switch
    {
        "sse" => "http",
        "http" => "http",
        "stdio" => "stdio",
        _ => transport.ToLowerInvariant()
    };

    /// <summary>
    /// 解析 KEY=VALUE 参数列表；空数组返回空字典，格式非法时输出错误并返回 null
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
    /// 移除 MCP 服务器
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
            AnsiConsole.MarkupLine($"[green]✓[/] {message}");
            removed = true;
        }

        if (!removed)
        {
            var message = CliStrings.Format("McpNotFoundFormat", Markup.Escape(name));
            AnsiConsole.MarkupLine($"[yellow]{message}[/]");
        }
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
    /// 以 JSON 输出 list 结果（scope sections 数组，供机器消费；本机信任域内敏感值原样输出）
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
    /// McpServerConfig 到 JSON 投影的映射（Env/Headers 原样：可见性由桌面 UI 控制）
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
        server.Enabled ?? true);
}

/// <summary>
/// mcp list --json 的单个 scope section
/// </summary>
public sealed record McpScopeJson(string Scope, string Path, IReadOnlyList<McpServerJsonItem> Servers);

/// <summary>
/// mcp list --json 的单条输出契约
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
    bool Enabled = true);
