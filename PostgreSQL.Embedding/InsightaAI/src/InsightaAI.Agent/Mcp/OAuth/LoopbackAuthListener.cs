namespace InsightaAI.Agent.Mcp.OAuth;

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

/// <summary>
/// loopback 回调监听：收 OAuth 授权码。SDK 的 <c>AuthorizationRedirectDelegate</c> 契约要求客户端
/// 自行完成「打开浏览器 → 等授权服务器重定向回 loopback → 捕获 query 中的 code」。
/// 监听 localhost 根前缀（任何路径形态都接住），按 query 参数判定：带 code/error 的请求视为回调，
/// 其余请求（favicon、端口探测等）回 404 后继续等待。通道无关：不依赖终端，chat / run / desktop 行为一致。
/// </summary>
public sealed class LoopbackAuthListener : IDisposable
{
    /// <summary>授权等待超时（秒）：浏览器弹了但用户没理时的兜底，防止 agent loop 无限挂起。</summary>
    public const int DefaultTimeoutSeconds = 180;

    private readonly HttpListener _listener;
    private bool _stopped;

    /// <summary>实际绑定的 loopback 端口（构造成功后可用）。</summary>
    public int Port { get; }

    public LoopbackAuthListener(int port)
    {
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{port}/");
        _listener.Start();
        Port = port;
    }

    /// <summary>
    /// 尝试绑定端口；被占用返回 false（不抛异常），调用方据此走重探测 + 丢弃旧 DCR 注册的兜底。
    /// </summary>
    public static bool TryCreate(int port, out LoopbackAuthListener listener)
    {
        try
        {
            listener = new LoopbackAuthListener(port);
            return true;
        }
        catch (HttpListenerException)
        {
            listener = null!;
            return false;
        }
    }

    /// <summary>探测一个空闲的 loopback 高位端口（TcpListener 绑定 0 端口取分配值）。存在极小竞态窗口，业界标准做法。</summary>
    public static int FindAvailablePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    /// <summary>
    /// 等待授权回调。返回授权码；用户在授权页拒绝则抛
    /// <see cref="InvalidOperationException"/>；取消/超时（<paramref name="cancellationToken"/>）传播
    /// <see cref="OperationCanceledException"/>。浏览器打开由调用方先行完成（<see cref="OpenBrowser"/>），
    /// 两个动作分开保证本方法可被单测直接驱动（不真弹浏览器）。
    /// </summary>
    public async Task<string> WaitForCodeAsync(CancellationToken cancellationToken)
    {
        // 不主动 Stop：Stop 会让挂起的 GetContextAsync 抛 HttpListenerException/ObjectDisposedException，
        // 与 WaitAsync(token) 的取消竞争后可能污染上层错误类型。WaitAsync 负责取消传播，
        // Dispose 由 lease/finally 在授权流程退出时统一完成。
        while (true)
        {
            var contextTask = _listener.GetContextAsync();
            // 取消/Dispose 会让内层 GetContextAsync 以 HttpListenerException/ObjectDisposedException
            // fault，而 WaitAsync 此时已不再等待它：挂观察者避免 UnobservedTaskException。
            _ = contextTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            var context = await contextTask.WaitAsync(cancellationToken).ConfigureAwait(false);

            var code = context.Request.QueryString["code"];
            var error = context.Request.QueryString["error"];
            if (string.IsNullOrEmpty(code) && string.IsNullOrEmpty(error))
            {
                Reject(context);
                continue;
            }

            Complete(context, success: string.IsNullOrEmpty(error));

            if (!string.IsNullOrEmpty(error))
            {
                throw new InvalidOperationException($"Authorization was denied by the resource owner: {error}");
            }

            return code!;
        }
    }

    public void Dispose()
    {
        if (!_stopped)
        {
            _stopped = true;
            _listener.Close();
        }
    }

    /// <summary>用系统默认浏览器打开授权 URL；打开失败抛引导性错误（含手动打开的 URL）。</summary>
    public static void OpenBrowser(Uri authorizationUri)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = authorizationUri.ToString(),
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to launch a browser for authorization. Open this URL manually: {authorizationUri}", ex);
        }
    }

    private static void Reject(HttpListenerContext context)
    {
        try
        {
            context.Response.StatusCode = 404;
            context.Response.Close();
        }
        catch
        {
            // 客户端已断开等场景，响应失败不影响等待
        }
    }

    private static void Complete(HttpListenerContext context, bool success)
    {
        try
        {
            var html = success
                ? """
                  <!DOCTYPE html>
                  <html><head><meta charset="utf-8"><title>Insighta</title></head>
                  <body style="font-family: sans-serif; text-align: center; padding-top: 4rem;">
                  <p>Authentication complete. You may close this window.</p>
                  </body></html>
                  """
                : """
                  <!DOCTYPE html>
                  <html><head><meta charset="utf-8"><title>Insighta</title></head>
                  <body style="font-family: sans-serif; text-align: center; padding-top: 4rem;">
                  <p>Authorization denied. You may close this window.</p>
                  </body></html>
                  """;
            var bytes = System.Text.Encoding.UTF8.GetBytes(html);
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }
        catch
        {
            // 浏览器可能已断开，响应失败不影响授权结果
        }
    }
}
