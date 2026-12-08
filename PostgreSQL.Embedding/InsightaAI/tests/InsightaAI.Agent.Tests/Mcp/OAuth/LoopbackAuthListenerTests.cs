namespace InsightaAI.Agent.Tests.Mcp.OAuth;

using System.Net;
using System.Net.Http;
using InsightaAI.Agent.Mcp.OAuth;

/// <summary>
/// LoopbackAuthListener 测试：纯 HTTP 驱动（不真弹浏览器），覆盖 code 回调、error 回调、
/// 无关请求 404 后继续等待、取消传播、端口探测可用性。
/// </summary>
public class LoopbackAuthListenerTests
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        // 关闭自动重定向：回调请求就是普通 GET，SDK 场景里浏览器直连 loopback
        AllowAutoRedirect = false,
    });

    [Fact]
    public void FindAvailablePort_Should_Return_Bindable_Port()
    {
        var port = LoopbackAuthListener.FindAvailablePort();

        // 探测返回的端口此刻应可被 HttpListener 绑定（极小竞态窗口下可能失败，重试语义在真实流程中由重授权承担）
        using var listener = new LoopbackAuthListener(port);
        Assert.True(listener is not null);
    }

    [Fact]
    public async Task WaitForCodeAsync_Should_Return_Code_From_Callback()
    {
        var port = LoopbackAuthListener.FindAvailablePort();
        using var listener = new LoopbackAuthListener(port);

        var waitTask = listener.WaitForCodeAsync(CancellationToken.None);
        await CallbackAsync(port, "?code=abc123&state=xyz");

        var code = await waitTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("abc123", code);
    }

    [Fact]
    public async Task WaitForCodeAsync_Should_Throw_When_User_Denied()
    {
        var port = LoopbackAuthListener.FindAvailablePort();
        using var listener = new LoopbackAuthListener(port);

        var waitTask = listener.WaitForCodeAsync(CancellationToken.None);
        await CallbackAsync(port, "?error=access_denied&error_description=user+clicked+deny");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => waitTask.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains("access_denied", ex.Message);
    }

    [Fact]
    public async Task WaitForCodeAsync_Should_Ignore_Unrelated_Requests_Then_Accept_Callback()
    {
        var port = LoopbackAuthListener.FindAvailablePort();
        using var listener = new LoopbackAuthListener(port);

        var waitTask = listener.WaitForCodeAsync(CancellationToken.None);
        // 模拟浏览器 favicon 等无关请求（无 code/error）：应回 404 并继续等待
        await Client.GetAsync($"http://localhost:{port}/favicon.ico");
        await CallbackAsync(port, "?code=late_code");

        var code = await waitTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("late_code", code);
    }

    [Fact]
    public async Task WaitForCodeAsync_Should_Propagate_Cancellation()
    {
        var port = LoopbackAuthListener.FindAvailablePort();
        using var listener = new LoopbackAuthListener(port);
        using var cts = new CancellationTokenSource(200);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => listener.WaitForCodeAsync(cts.Token));
    }

    private static async Task CallbackAsync(int port, string query)
    {
        // 等待监听就绪（构造即 Start，但异步调度下首次连接偶发拒绝，重试几次）
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await Client.GetAsync($"http://localhost:{port}/{query}");
                Assert.True(
                    response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound,
                    $"unexpected status {response.StatusCode}");
                return;
            }
            catch (Exception) when (attempt < 10)
            {
                await Task.Delay(50);
            }
        }
    }
}
