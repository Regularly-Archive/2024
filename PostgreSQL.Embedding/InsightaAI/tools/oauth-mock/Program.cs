using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;

// InsightaAI MCP OAuth 实弹 mock：同一进程两个 HttpListener
//   AS  : http://127.0.0.1:5401   (DCR / authorize / token / metadata)
//   RS  : http://127.0.0.1:5402   (MCP over HTTP, Bearer 校验, ping 工具)
// 仅监听 loopback，仅供验证，不用于生产。

const string AsBase = "http://127.0.0.1:5401";
const string RsBase = "http://127.0.0.1:5402";
const string Resource = "http://127.0.0.1:5402/mcp";

var codes = new ConcurrentDictionary<string, PendingCode>(StringComparer.Ordinal);
var tokens = new ConcurrentDictionary<string, string>(StringComparer.Ordinal); // access_token -> "ok"
var json = new JsonSerializerOptions { WriteIndented = false };

Console.WriteLine($"[oauth-mock] AS  {AsBase}");
Console.WriteLine($"[oauth-mock] RS  {Resource}");
Console.WriteLine("[oauth-mock] Ctrl+C to stop.");

using var asListener = new HttpListener();
asListener.Prefixes.Add(AsBase + "/");
asListener.Start();
using var rsListener = new HttpListener();
rsListener.Prefixes.Add(RsBase + "/");
rsListener.Start();

var asTask = Task.Run(() => RunListenerAsync(asListener, HandleAsAsync));
var rsTask = Task.Run(() => RunListenerAsync(rsListener, HandleRsAsync));

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    asListener.Stop();
    rsListener.Stop();
};

await Task.WhenAll(asTask, rsTask);

async Task RunListenerAsync(HttpListener listener, Func<HttpListenerContext, Task> handler)
{
    while (listener.IsListening)
    {
        HttpListenerContext ctx;
        try { ctx = await listener.GetContextAsync(); }
        catch (HttpListenerException) { break; }
        catch (ObjectDisposedException) { break; }

        _ = Task.Run(async () =>
        {
            try
            {
                Console.WriteLine($"[oauth-mock] {ctx.Request.HttpMethod} {ctx.Request.Url}");
                await handler(ctx);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[oauth-mock] error: {ex}");
                try { await RespondAsync(ctx, 500, "text/plain", ex.Message); } catch { /* ignore */ }
            }
            finally
            {
                try { ctx.Response.Close(); } catch { /* ignore */ }
            }
        });
    }
}

// ---------------- OAuth AS ----------------

async Task HandleAsAsync(HttpListenerContext ctx)
{
    var req = ctx.Request;
    var path = req.Url!.AbsolutePath;
    var query = HttpUtility.ParseQueryString(req.Url.Query);

    if (path == "/.well-known/oauth-authorization-server" || path == "/.well-known/openid-configuration")
    {
        var metadata = new JsonObject
        {
            ["issuer"] = AsBase,
            ["authorization_endpoint"] = AsBase + "/authorize",
            ["token_endpoint"] = AsBase + "/token",
            ["registration_endpoint"] = AsBase + "/register",
            ["response_types_supported"] = new JsonArray("code"),
            ["grant_types_supported"] = new JsonArray("authorization_code", "refresh_token"),
            ["code_challenge_methods_supported"] = new JsonArray("S256"),
            ["scopes_supported"] = new JsonArray("mcp_all"),
            ["token_endpoint_auth_methods_supported"] = new JsonArray("none", "client_secret_post"),
        };
        await RespondJsonAsync(ctx, 200, metadata);
        return;
    }

    if (path == "/register" && req.HttpMethod == "POST")
    {
        var body = await ReadBodyAsync(req);
        Console.WriteLine($"[oauth-mock] DCR body: {body}");
        var clientId = "mock-client-" + Guid.NewGuid().ToString("N")[..8];
        await RespondJsonAsync(ctx, 201, new JsonObject
        {
            ["client_id"] = clientId,
            ["client_secret"] = "mock-secret",
            ["token_endpoint_auth_method"] = "client_secret_post",
            ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
            ["response_types"] = new JsonArray("code"),
        });
        return;
    }

    if (path == "/authorize")
    {
        var redirectUri = query["redirect_uri"] ?? "";
        var state = query["state"] ?? "";
        var challenge = query["code_challenge"] ?? "";
        var scope = query["scope"] ?? "";
        var code = "code-" + Guid.NewGuid().ToString("N")[..12];
        codes[code] = new PendingCode(redirectUri, state, challenge, scope);

        // 自动授权页：无需人工点击，直接 302 回 loopback（验证脚本无交互）
        var sep = redirectUri.Contains('?') ? "&" : "?";
        var location = $"{redirectUri}{sep}code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}";
        Console.WriteLine($"[oauth-mock] authorize -> {location}");
        ctx.Response.StatusCode = 302;
        ctx.Response.RedirectLocation = location;
        return;
    }

    if (path == "/token" && req.HttpMethod == "POST")
    {
        var body = await ReadBodyAsync(req);
        var form = HttpUtility.ParseQueryString(body);
        var grantType = form["grant_type"];

        if (grantType == "authorization_code")
        {
            var code = form["code"] ?? "";
            if (!codes.TryRemove(code, out var pending))
            {
                await RespondJsonAsync(ctx, 400, new JsonObject { ["error"] = "invalid_grant" });
                return;
            }

            // PKCE S256 校验（mock 也走一遍，确保 SDK 传了 code_verifier）
            var verifier = form["code_verifier"] ?? "";
            var computed = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            if (!string.Equals(computed, pending.CodeChallenge, StringComparison.Ordinal))
            {
                Console.WriteLine($"[oauth-mock] PKCE mismatch: computed={computed} expected={pending.CodeChallenge}");
                await RespondJsonAsync(ctx, 400, new JsonObject { ["error"] = "invalid_grant" });
                return;
            }

            var access = "access-" + Guid.NewGuid().ToString("N");
            var refresh = "refresh-" + Guid.NewGuid().ToString("N");
            tokens[access] = "ok";
            Console.WriteLine($"[oauth-mock] issued access={access[..12]}... scope={pending.Scope}");

            await RespondJsonAsync(ctx, 200, new JsonObject
            {
                ["access_token"] = access,
                ["refresh_token"] = refresh,
                ["token_type"] = "Bearer",
                ["expires_in"] = 3600,
                ["scope"] = pending.Scope,
            });
            return;
        }

        if (grantType == "refresh_token")
        {
            var access = "access-" + Guid.NewGuid().ToString("N");
            tokens[access] = "ok";
            await RespondJsonAsync(ctx, 200, new JsonObject
            {
                ["access_token"] = access,
                ["refresh_token"] = "refresh-" + Guid.NewGuid().ToString("N"),
                ["token_type"] = "Bearer",
                ["expires_in"] = 3600,
                ["scope"] = "mcp_all",
            });
            return;
        }

        await RespondJsonAsync(ctx, 400, new JsonObject { ["error"] = "unsupported_grant_type" });
        return;
    }

    await RespondAsync(ctx, 404, "text/plain", "not found");
}

// ---------------- MCP Resource Server ----------------

async Task HandleRsAsync(HttpListenerContext ctx)
{
    var req = ctx.Request;
    var path = req.Url!.AbsolutePath;

    if (path == "/.well-known/oauth-protected-resource")
    {
        await RespondJsonAsync(ctx, 200, new JsonObject
        {
            ["resource"] = Resource,
            ["authorization_servers"] = new JsonArray(AsBase),
            ["scopes_supported"] = new JsonArray("mcp_all"),
            ["bearer_methods_supported"] = new JsonArray("header"),
        });
        return;
    }

    if (path != "/mcp")
    {
        await RespondAsync(ctx, 404, "text/plain", "not found");
        return;
    }

    var auth = req.Headers["Authorization"] ?? "";
    if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
        !tokens.ContainsKey(auth[7..].Trim()))
    {
        ctx.Response.StatusCode = 401;
        ctx.Response.Headers.Add("WWW-Authenticate",
            $"Bearer resource_metadata=\"{RsBase}/.well-known/oauth-protected-resource\", scope=\"mcp_all\", error=\"insufficient_scope\"");
        await RespondAsync(ctx, 401, "application/json",
            "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32001,\"message\":\"Unauthorized\"},\"id\":null}");
        return;
    }

    if (req.HttpMethod == "DELETE")
    {
        ctx.Response.StatusCode = 204;
        return;
    }

    if (req.HttpMethod != "POST")
    {
        await RespondAsync(ctx, 405, "text/plain", "method not allowed");
        return;
    }

    var body = await ReadBodyAsync(req);
    Console.WriteLine($"[oauth-mock] MCP body: {body}");
    var node = JsonNode.Parse(body) as JsonObject;
    var method = node?["method"]?.GetValue<string>();
    var id = node?["id"]?.DeepClone();

    JsonObject result = method switch
    {
        "initialize" => new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject { ["name"] = "oauth-mock-rs", ["version"] = "1.0.0" },
        },
        "notifications/initialized" => new JsonObject(),
        "tools/list" => new JsonObject
        {
            ["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "ping",
                    ["description"] = "Returns pong (OAuth mock RS).",
                    ["inputSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject(),
                        ["required"] = new JsonArray(),
                    },
                },
            },
        },
        "tools/call" => new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = "pong" },
            },
            ["isError"] = false,
        },
        _ => new JsonObject(),
    };

    ctx.Response.Headers.Add("Mcp-Session-Id", "oauth-mock-session");
    if (method == "notifications/initialized")
    {
        ctx.Response.StatusCode = 202;
        return;
    }

    var response = new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id ?? JsonValue.Create(0),
        ["result"] = result,
    };
    await RespondJsonAsync(ctx, 200, response);
}

// ---------------- Helpers ----------------

static async Task<string> ReadBodyAsync(HttpListenerRequest req)
{
    using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
    return await reader.ReadToEndAsync();
}

static async Task RespondJsonAsync(HttpListenerContext ctx, int status, JsonObject body)
    => await RespondAsync(ctx, status, "application/json", body.ToJsonString());

static async Task RespondAsync(HttpListenerContext ctx, int status, string contentType, string body)
{
    ctx.Response.StatusCode = status;
    ctx.Response.ContentType = contentType + "; charset=utf-8";
    var bytes = Encoding.UTF8.GetBytes(body);
    ctx.Response.ContentLength64 = bytes.Length;
    await ctx.Response.OutputStream.WriteAsync(bytes);
}

static string Base64Url(byte[] bytes)
    => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

internal sealed record PendingCode(string RedirectUri, string State, string CodeChallenge, string Scope);
