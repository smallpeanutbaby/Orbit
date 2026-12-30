using System.Net;
using System.Text;
using Orbit.Client;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>使用内存 SSE 响应验证断线、节点选择、灰度标识、授权失效与协议校验。</summary>
public sealed class StreamClientTests
{
    private static readonly Uri[] Nodes = [new("https://one.local"), new("https://two.local")];

    private sealed class Frames(Func<int, string> next) : HttpMessageHandler
    {
        internal List<RecordedRequest> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(new(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), null,
                request.Headers.Accept.Single().MediaType));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(next(Calls.Count), Encoding.UTF8, "text/event-stream")
            });
        }
    }

    private static string Change(long revision, string key = "orders") =>
        "event: config\r\ndata: {\"namespaceId\":\"public\",\"group\":\"DEFAULT_GROUP\",\"key\":\"" + key +
        "\",\"revision\":" + revision + ",\"deleted\":" + (revision == 0 ? "true" : "false") + "}\r\n\r\n";

    /// <summary>第一条连接正常结束时换节点。新节点重复的首帧不重复交付，修订号降低仍需通知。</summary>
    [Fact]
    public async Task ReconnectsWithoutDuplicatingTheFirstRevision()
    {
        var frames = new Frames(i => i == 1 ? Change(30) : Change(30) + "event: ping\ndata: {}\n\n" + Change(9) + Change(0));
        using var http = new HttpClient(frames);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var client = new OrbitClient(http, Nodes, "sample", clientId: "gray 1", appId: "sales-web");
        await using var iter = client.Configs.StreamAsync(new("orders"), stop.Token).GetAsyncEnumerator();
        foreach (var revision in new long[] { 30, 9, 0 })
        {
            Assert.True(await iter.MoveNextAsync());
            Assert.Equal(revision, iter.Current.Revision);
            Assert.Equal(revision == 0, iter.Current.Deleted);
        }
        Assert.Equal(new[] { "one.local", "two.local" }, frames.Calls.Select(c => c.Uri.Host));
        Assert.All(frames.Calls, call =>
        {
            Assert.Equal("Bearer sample", call.Auth);
            Assert.Equal("text/event-stream", call.MediaType);
            Assert.Equal("/api/v1/configs/stream", call.Uri.AbsolutePath);
            Assert.Contains("appId=sales-web", call.Uri.Query);
            Assert.Contains("clientId=gray%201", call.Uri.Query);
        });
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => iter.MoveNextAsync().AsTask());
        Assert.Equal(2, frames.Calls.Count);
    }

    /// <summary>正常空路由表、断线保护空路由表及恢复后的空路由表，三种通知不能被过滤为一条。</summary>
    [Fact]
    public async Task SignalsDisconnectAndRecovery()
    {
        var frames = new Frames(_ => "event: service\ndata: {\"items\":[]}\n\n");
        using var http = new HttpClient(frames);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var client = new OrbitClient(http, Nodes);
        await using var iter = client.Services.StreamAsync("orders", zones: ["east"], ct: stop.Token).GetAsyncEnumerator();
        foreach (var stale in new[] { false, true, false })
        {
            Assert.True(await iter.MoveNextAsync());
            Assert.Empty(iter.Current.Value);
            Assert.Equal(stale, iter.Current.IsStale);
        }
        Assert.All(frames.Calls, call => Assert.Contains("zones=east&availableOnly=true", call.Uri.Query));
    }

    /// <summary>撤销凭据后立即终止订阅，不把拒绝当作临时网络故障。</summary>
    [Fact]
    public async Task DoesNotReconnectWithRevokedCredential()
    {
        var frames = new Frames(_ => Change(1) + "event: denied\ndata: {}\n\n");
        using var http = new HttpClient(frames);
        var client = new OrbitClient(http, Nodes);
        await using var iter = client.Configs.StreamAsync(new("orders")).GetAsyncEnumerator();
        Assert.True(await iter.MoveNextAsync());
        var error = await Assert.ThrowsAsync<OrbitException>(() => iter.MoveNextAsync().AsTask());
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Single(frames.Calls);
    }

    /// <summary>服务端返回其他键时立即报错，不能把错误通知混入当前配置。</summary>
    [Fact]
    public async Task RejectsDifferentResource()
    {
        var frames = new Frames(_ => Change(42, "billing"));
        using var http = new HttpClient(frames);
        var client = new OrbitClient(http, Nodes);
        await using var iter = client.Configs.StreamAsync(new("orders")).GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidDataException>(() => iter.MoveNextAsync().AsTask());
        Assert.Single(frames.Calls);
    }

    /// <summary>错误页或普通 JSON 响应不应被当作正常 EOF 无限重连。</summary>
    [Fact]
    public async Task RequiresEventStreamMediaType()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, Nodes);
        await using var iter = client.Configs.StreamAsync(new("orders")).GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidDataException>(() => iter.MoveNextAsync().AsTask());
        Assert.Single(handler.Calls);
    }
}
