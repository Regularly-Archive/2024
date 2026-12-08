namespace InsightaAI.Agent.Mcp.OAuth;

/// <summary>
/// OAuth 凭据的身份三元组：(server 名, 端点 URL, 配置 scope)。
/// 存储键由此派生——同一 server 名在不同 scope 或不同 endpoint 下各自持有独立凭据，
/// 杜绝「token 被发给另一个端点」这类跨身份串用。
/// </summary>
public sealed record McpOAuthCredentialIdentity(string ServerName, string EndpointUrl, string Scope);
