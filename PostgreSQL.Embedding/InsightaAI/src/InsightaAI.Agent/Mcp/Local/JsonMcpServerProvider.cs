using System.Text.Json;

namespace InsightaAI.Agent.Mcp.Local;

/// <summary>
/// 从 JSON 文件读取 MCP 服务器配置
/// </summary>
public class JsonMcpServerProvider : IMcpServerProvider
{
    private readonly string _configPath;
    private readonly string? _scope;

    public string ProviderName => "json";

    /// <param name="scope">
    /// 配置归属 scope（"global"/"project"），加载后注入每条 <see cref="McpServerConfig.Scope"/>，
    /// 供 OAuth 凭据身份派生使用；null 表示 provider 不感知 scope。
    /// </param>
    public JsonMcpServerProvider(string configPath, string? scope = null)
    {
        _configPath = configPath;
        _scope = scope;
    }

    public async Task<IReadOnlyList<McpServerConfig>> GetServersAsync(CancellationToken cancellationToken = default)
    {
        var configFile = await LoadConfigAsync(cancellationToken);
        return configFile.Servers.Values.Select(TagScope).ToList();
    }

    public async Task<McpServerConfig?> GetServerAsync(string name, CancellationToken cancellationToken = default)
    {
        var configFile = await LoadConfigAsync(cancellationToken);
        return configFile.Servers.TryGetValue(name, out var config) ? TagScope(config) : null;
    }

    private McpServerConfig TagScope(McpServerConfig config)
        => _scope is null ? config : config with { Scope = _scope };

    public async Task AddServerAsync(McpServerConfig config, CancellationToken cancellationToken = default)
    {
        var configFile = await LoadConfigAsync(cancellationToken);
        configFile.Servers[config.Name] = config;
        await SaveConfigAsync(configFile, cancellationToken);
    }

    public async Task RemoveServerAsync(string name, CancellationToken cancellationToken = default)
    {
        var configFile = await LoadConfigAsync(cancellationToken);
        configFile.Servers.Remove(name);
        await SaveConfigAsync(configFile, cancellationToken);
    }

    private async Task<McpConfigFile> LoadConfigAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_configPath))
        {
            return new McpConfigFile();
        }

        var json = await File.ReadAllTextAsync(_configPath, cancellationToken);
        return JsonSerializer.Deserialize<McpConfigFile>(json, JsonOptions) ?? new McpConfigFile();
    }

    private async Task SaveConfigAsync(McpConfigFile config, CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(_configPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // 原子写：先写临时文件再替换，避免进程中断/并发写损坏 mcp.json
        var tmpPath = _configPath + ".tmp";
        var json = JsonSerializer.Serialize(config, JsonOptions);
        await File.WriteAllTextAsync(tmpPath, json, cancellationToken);
        File.Move(tmpPath, _configPath, overwrite: true);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
}
