using System.CommandLine;
using System.CommandLine.IO;
using System.CommandLine.Parsing;
using System.Text.Json;
using InsightaAI.Agent.Cli.Commands;
using InsightaAI.Agent.Cli.Localization;
using InsightaAI.Agent.Mcp;
using InsightaAI.Agent.Mcp.OAuth;
using InsightaAI.Agent.Storage.McpOAuth;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace InsightaAI.Agent.Cli.Tests;

/// <summary>
/// login/logout 的 auth 门禁：非 OAuth server（headers / stdio）必须拒绝，绝不建连、绝不假成功。
/// 这是 code review 认定「假成功」缺陷的回归锁定。
/// </summary>
public class McpLoginGateTests
{
    [Theory]
    [InlineData("http", null)]   // 静态 headers：Validate 放行，但不是登录目标
    [InlineData("stdio", null)]  // stdio 无 auth
    public void IsOAuth_Rejects_Targets_That_Validate_Allows(string transport, string? auth)
    {
        var config = new McpServerConfig { Name = "s", Transport = transport, Auth = auth };

        // 正是「假成功」缺陷的根源：Validate 对空 auth 让步（合法非 OAuth 配置），
        // 所以登录判据必须用 IsOAuth，不能复用 Validate == null。
        Assert.Null(McpOAuthValidation.Validate(config));
        Assert.False(McpOAuthValidation.IsOAuth(config));
    }

    [Fact]
    public void IsOAuth_Rejects_Unknown_Auth_Value()
    {
        var config = new McpServerConfig { Name = "s", Transport = "http", Auth = "none" };

        Assert.False(McpOAuthValidation.IsOAuth(config));
        Assert.NotNull(McpOAuthValidation.Validate(config));
    }

    [Theory]
    [InlineData("oauth")]
    [InlineData("OAuth")]
    [InlineData("OAUTH")]
    public void IsOAuth_Accepts_CaseInsensitive(string auth)
    {
        var config = new McpServerConfig { Name = "s", Transport = "http", Auth = auth };
        Assert.True(McpOAuthValidation.IsOAuth(config));
    }

    [Fact]
    public void IsOAuth_Is_False_For_Whitespace()
    {
        Assert.False(McpOAuthValidation.IsOAuth(new McpServerConfig { Name = "s", Transport = "http", Auth = "  " }));
    }

    [Fact]
    public void Login_Command_Exposes_Timeout_And_Scope()
    {
        var login = new McpCommand().Create().Subcommands.First(c => c.Name == "login");

        static bool HasAlias(Option option, string alias) =>
            option.Aliases.Contains(alias) || option.Name == alias.TrimStart('-');

        Assert.Contains(login.Options, o => HasAlias(o, "--timeout"));
        Assert.Contains(login.Options, o => HasAlias(o, "--scope"));
        Assert.Contains(login.Options, o => HasAlias(o, "--json"));
    }
}

/// <summary>
/// login/logout/remove 的行为级回归：临时配置文件 + 临时凭据库，绝不触碰真实
/// ~/.agents/mcp.json 与 ~/.insighta/insighta.db。
/// 「非 OAuth 必须拒绝」正是 code review 认定的假成功缺陷。
/// </summary>
[Collection("Console output")]
public class McpLoginBehaviorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _globalPath;
    private readonly string _projectPath;
    private readonly string _dbPath;

    public McpLoginBehaviorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mcplogingate_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _globalPath = Path.Combine(_tempDir, "global.json");
        _projectPath = Path.Combine(_tempDir, "project.json");
        _dbPath = Path.Combine(_tempDir, "creds.db");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // temp cleanup best-effort
        }
    }

    private static void WriteServer(string configPath, string name, IDictionary<string, object> server)
    {
        // McpServerConfig.Name is a required JSON property: the entry must carry it,
        // the dictionary key alone is not enough for deserialization.
        var entry = new Dictionary<string, object>(server) { ["name"] = name };
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["servers"] = new Dictionary<string, object> { [name] = entry },
        });
        File.WriteAllText(configPath, json);
    }

    private static IDictionary<string, object> HttpServer(string endpoint, string? auth = null) =>
        auth is null
            ? new Dictionary<string, object> { ["transport"] = "http", ["endpoint"] = endpoint }
            : new Dictionary<string, object> { ["transport"] = "http", ["endpoint"] = endpoint, ["auth"] = auth };

    private async Task<(string Stdout, string Stderr)> InvokeAsync(McpCommand cmd, string args)
    {
        var root = cmd.Create();
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var parse = root.Parse(args);
            if (parse.Errors.Count > 0)
            {
                throw new InvalidOperationException(
                    "PARSE ERRORS: " + string.Join("; ", parse.Errors.Select(e => e.Message)));
            }

            // Handlers write via Console.Out/Console.Error (captured by SetOut/SetError above);
            // the TestConsole satisfies the beta4 InvokeAsync(ParseResult, IConsole) signature.
            await parse.InvokeAsync(new TestConsole());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }

        return (stdout.ToString(), stderr.ToString());
    }

    private McpCommand CreateCommand()
    {
        var cmd = new McpCommand(_globalPath, _projectPath);
        cmd.OAuthStoreFactoryOverride = () => new SqliteMcpOAuthCredentialStore(_dbPath);
        return cmd;
    }

    [Fact]
    public async Task Login_HeadersServer_IsRejected_BeforeConnectionFlow()
    {
        WriteServer(_globalPath, "svc", HttpServer("https://x.example/mcp"));
        var cmd = CreateCommand();
        var flowStarted = false;
        cmd.LoginFlowOverride = (_, _) =>
        {
            flowStarted = true;
            return Task.FromResult<IList<McpClientTool>>([]);
        };

        var (_, stderr) = await InvokeAsync(cmd, "mcp login svc --json");

        Assert.False(flowStarted);
        Assert.Contains("\"ok\":false", stderr);
    }

    [Fact]
    public async Task Login_OAuthServer_RunsFlow_AndReportsSuccess()
    {
        WriteServer(_globalPath, "svc", HttpServer("https://x.example/mcp", auth: "oauth"));
        var cmd = CreateCommand();
        McpServerConfig? received = null;
        cmd.LoginFlowOverride = (config, _) =>
        {
            received = config;
            return Task.FromResult<IList<McpClientTool>>([]);
        };

        var (stdout, _) = await InvokeAsync(cmd, "mcp login svc --json");

        Assert.NotNull(received);
        Assert.Equal("oauth", received!.Auth, ignoreCase: true);
        Assert.Equal("https://x.example/mcp", received.Endpoint);
        Assert.Contains("\"ok\":true", stdout);
    }

    [Fact]
    public async Task Login_StdioWithOAuth_FailsValidation_WithoutFlow()
    {
        WriteServer(_globalPath, "svc", new Dictionary<string, object>
        {
            ["transport"] = "stdio",
            ["command"] = "echo",
            ["auth"] = "oauth",
        });
        var cmd = CreateCommand();
        var flowStarted = false;
        cmd.LoginFlowOverride = (_, _) =>
        {
            flowStarted = true;
            return Task.FromResult<IList<McpClientTool>>([]);
        };

        var (_, stderr) = await InvokeAsync(cmd, "mcp login svc --json");

        Assert.False(flowStarted);
        Assert.Contains("\"ok\":false", stderr);
    }

    [Fact]
    public async Task Logout_OAuthServer_ClearsTokens_ForExactIdentity()
    {
        WriteServer(_globalPath, "svc", HttpServer("https://x.example/mcp", auth: "oauth"));
        var cmd = CreateCommand();
        var store = new SqliteMcpOAuthCredentialStore(_dbPath);
        var identity = McpOAuthValidation.CreateIdentity(new McpServerConfig
        {
            Name = "svc",
            Transport = "http",
            Endpoint = "https://x.example/mcp",
            Scope = "global",
        });
        await store.CreateTokenCache(identity).StoreTokensAsync(new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "access-at-token",
            RefreshToken = "refresh-at-token",
            ExpiresIn = 3600,
            ObtainedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);

        var (stdout, _) = await InvokeAsync(cmd, "mcp logout svc --json");

        Assert.Contains("\"ok\":true", stdout);
        var status = await store.GetTokenStatusAsync(identity);
        Assert.False(status.HasToken);
    }

    [Fact]
    public async Task Logout_LeavesSameNameCredentialOfAnotherEndpointIntact()
    {
        WriteServer(_globalPath, "svc", HttpServer("https://x.example/mcp", auth: "oauth"));
        var cmd = CreateCommand();
        var store = new SqliteMcpOAuthCredentialStore(_dbPath);
        var target = new McpOAuthCredentialIdentity("svc", "https://x.example/mcp", "global");
        var other = new McpOAuthCredentialIdentity("svc", "https://other.example/mcp", "global");
        await SeedTokenAsync(store, target);
        await SeedTokenAsync(store, other);

        await InvokeAsync(cmd, "mcp logout svc --json");

        // 身份键 = endpoint+name+scope：同名但不同 endpoint 的凭据必须原样保留。
        Assert.False((await store.GetTokenStatusAsync(target)).HasToken);
        Assert.True((await store.GetTokenStatusAsync(other)).HasToken);
    }

    [Fact]
    public async Task Logout_HeadersServer_IsRejected_BeforeStoreAccess()
    {
        WriteServer(_globalPath, "svc", HttpServer("https://x.example/mcp"));
        var cmd = CreateCommand();
        cmd.OAuthStoreFactoryOverride = () => throw new InvalidOperationException("store must not be touched");

        var (_, stderr) = await InvokeAsync(cmd, "mcp logout svc --json");

        Assert.Contains("\"ok\":false", stderr);
    }

    [Fact]
    public async Task Remove_OAuthServer_CleansCredentials_And_Config()
    {
        WriteServer(_globalPath, "svc", HttpServer("https://x.example/mcp", auth: "oauth"));
        var cmd = CreateCommand();
        var store = new SqliteMcpOAuthCredentialStore(_dbPath);
        var identity = McpOAuthValidation.CreateIdentity(new McpServerConfig
        {
            Name = "svc",
            Transport = "http",
            Endpoint = "https://x.example/mcp",
            Scope = "global",
        });
        await store.CreateTokenCache(identity).StoreTokensAsync(new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "access-at-token",
            ExpiresIn = 3600,
            ObtainedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);

        // remove has no --json option; authority assertions are the store and the config file.
        await InvokeAsync(cmd, "mcp remove svc");

        Assert.False((await store.GetTokenStatusAsync(identity)).HasToken);
        Assert.Null(store.LoadState(identity)); // 整行删除：不留无主 DCR client_secret
        Assert.DoesNotContain("svc", File.ReadAllText(_globalPath));
    }

    private static async Task SeedTokenAsync(
        SqliteMcpOAuthCredentialStore store,
        McpOAuthCredentialIdentity identity)
    {
        await store.CreateTokenCache(identity).StoreTokensAsync(new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "access-at-token",
            RefreshToken = "refresh-at-token",
            ExpiresIn = 3600,
            ObtainedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
    }
}
