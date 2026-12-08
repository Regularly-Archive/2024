namespace InsightaAI.Agent.Mcp;

using System.Text.Json.Serialization;

/// <summary>
/// MCP 服务器配置
/// </summary>
public record McpServerConfig
{
    /// <summary>服务器名称（唯一标识）</summary>
    public required string Name { get; init; }

    /// <summary>服务器描述</summary>
    public string? Description { get; init; }

    /// <summary>传输类型：stdio 或 http</summary>
    public required string Transport { get; init; }

    /// <summary>Stdio 模式：命令路径</summary>
    public string? Command { get; init; }

    /// <summary>Stdio 模式：命令参数</summary>
    public string[]? Args { get; init; }

    /// <summary>Stdio 模式：环境变量</summary>
    public Dictionary<string, string>? Env { get; init; }

    /// <summary>HTTP 模式：端点 URL</summary>
    public string? Endpoint { get; init; }

    /// <summary>HTTP 模式：请求头</summary>
    public Dictionary<string, string>? Headers { get; init; }

    /// <summary>
    /// HTTP 模式：认证方式（null/缺省 = 非认证场景，走静态 Headers；"oauth" = 显式 OAuth 授权码 + PKCE）
    /// </summary>
    public string? Auth { get; init; }

    /// <summary>
    /// HTTP OAuth 模式：请求的 scope 列表（null/空 = 不传 scope，由授权服务器默认决定）。
    /// JSON 键显式钉为 oauthScopes：全局 SnakeCaseLower 策略会把 OAuthScopes 拆成 o_auth_scopes。
    /// </summary>
    [JsonPropertyName("oauthScopes")]
    public string[]? OauthScopes { get; init; }

    /// <summary>
    /// 是否启用（null = 启用；存量配置无此字段，反序列化为 null 视为启用，写入时 null 不落盘）
    /// </summary>
    public bool? Enabled { get; init; }

    /// <summary>
    /// 配置归属 scope："global"（用户级 mcp.json）或 "project"（项目级 mcp.json）。
    /// 不落盘——scope 由加载它的 provider 按文件来源注入，仅用于 OAuth 凭据身份派生。
    /// </summary>
    [JsonIgnore]
    public string? Scope { get; init; }
}

/// <summary>
/// MCP 配置文件结构
/// </summary>
public record McpConfigFile
{
    /// <summary>服务器配置字典</summary>
    public Dictionary<string, McpServerConfig> Servers { get; init; } = [];
}
