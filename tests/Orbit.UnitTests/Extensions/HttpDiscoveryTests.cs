using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orbit.Extensions;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Extensions;

/// <summary>通过真实的 IHttpClientFactory 管道验证服务名改写、连接失败换实例和请求还原。</summary>
public sealed class HttpDiscoveryTests
{
    private readonly ServiceServer _server = new();
    private readonly Backend _backend = new();

    private sealed class Backend : HttpMessageHandler
    {
        internal ConcurrentQueue<(string Url, string? Host, string? Body)> Calls { get; } = [];
        internal Func<Uri, Exception?> Fail { get; set; } = _ => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var error = Fail(request.RequestUri!);
            var body = error is null && request.Content is { } content ? await content.ReadAsStringAsync(ct) : null;
            Calls.Enqueue((request.RequestUri!.AbsoluteUri, request.Headers.Host, body));
            return error is null ? new(HttpStatusCode.OK) { RequestMessage = request } : throw error;
        }
    }

    private static HttpRequestException Refused() => new(HttpRequestError.ConnectionError, "refused");

    private IHost Start(HttpMessageHandler? primary = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new());
        builder.AddOrbit(options =>
        {
            options.Endpoints.Add(new("http://orbit.local"));
            options.Handler = _server;
        });
        builder.Services.AddHttpClient("orders").AddOrbitDiscovery("orders")
            .ConfigurePrimaryHttpMessageHandler(() => primary ?? _backend);
        return builder.Build();
    }

    private static HttpClient Client(IHost host) => host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("orders");

    /// <summary>路径、查询和正文原样保留，响应中仍是服务名地址。HTTPS 用服务名校验证书，其他主机不改写。</summary>
    [Fact]
    public async Task SendsServiceNameRequestsToAnInstance()
    {
        _server.Publish(("::1", 1));
        using var host = Start();
        using var client = Client(host);
        Assert.Equal("http://orders/", client.BaseAddress!.AbsoluteUri);
        using var reply = await client.PostAsync("/api/items?q=a%2Fb&n=1", new StringContent("body"));
        Assert.Equal("http://orders/api/items?q=a%2Fb&n=1", reply.RequestMessage!.RequestUri!.AbsoluteUri);
        await client.GetAsync("https://ORDERS:7000/secure");
        using var custom = new HttpRequestMessage(HttpMethod.Get, "https://orders/secure") { Headers = { Host = "orders.example.com" } };
        await client.SendAsync(custom);
        await client.GetAsync("http://other.local/x");
        Assert.Equal(new (string, string?, string?)[]
        {
            ("http://[::1]:8080/api/items?q=a%2Fb&n=1", null, "body"), ("https://[::1]:8080/secure", "orders", null),
            ("https://[::1]:8080/secure", "orders.example.com", null), ("http://other.local/x", null, null)
        }, _backend.Calls);
        Assert.Equal(1, _server.Streams);
    }

    /// <summary>实例崩溃但租约未到期时，连接被拒绝的请求换实例完成，后续请求在冷却期内避开它。</summary>
    [Fact]
    public async Task MovesToAnotherInstanceWhenConnectionFails()
    {
        _server.Publish(("10.0.0.1", 10_000), ("10.0.0.2", 0.001));
        _backend.Fail = uri => uri.Host == "10.0.0.1" ? Refused() : null;
        using var host = Start();
        using var client = Client(host);
        for (var i = 0; i < 20; i++)
        {
            using var reply = await client.PostAsync("/", new StringContent("order"));
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        }
        Assert.Equal(20, _backend.Calls.Count(call => call.Body == "order"));
        Assert.Single(_backend.Calls, call => call.Url.Contains("10.0.0.1"));
    }

    /// <summary>重试次数有上限，请求发出后的错误不重试。失败后请求恢复为服务名，外层重试可以重新选择。</summary>
    [Fact]
    public async Task LimitsRetriesAndRestoresTheRequest()
    {
        _server.Publish(Enumerable.Range(1, 6).Select(i => ($"10.0.0.{i}", 1d)).ToArray());
        _backend.Fail = _ => Refused();
        using var host = Start();
        using var client = Client(host);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://orders/a");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request));
        Assert.Equal(3, _backend.Calls.Select(call => call.Url).Distinct().Count());
        Assert.Equal(3, _backend.Calls.Count);
        Assert.Equal("https://orders/a", request.RequestUri!.AbsoluteUri);
        Assert.Null(request.Headers.Host);

        _backend.Fail = _ => new HttpRequestException(HttpRequestError.ResponseEnded, "ended");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync("/", new StringContent("order")));
        Assert.Equal(4, _backend.Calls.Count);

        // 只有一个实例时没有可换的地址，立即返回错误。
        _server.Publish(("10.0.0.9", 1));
        _backend.Fail = _ => Refused();
        do { await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/")); }
        while (!_backend.Calls.Last().Url.Contains("10.0.0.9"));
        var before = _backend.Calls.Count;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/"));
        Assert.Equal(before + 1, _backend.Calls.Count);
    }

    /// <summary>用真实的 SocketsHttpHandler 核对连接超时的异常形态。调用方取消时不再尝试其他实例。</summary>
    [Fact]
    public async Task TreatsConnectTimeoutAsUnreachable()
    {
        _server.Publish(("10.0.0.1", 1), ("10.0.0.2", 1));
        var attempts = new ConcurrentQueue<string>();
        using var stop = new CancellationTokenSource();
        using var host = Start(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
            ConnectCallback = async (context, ct) =>
            {
                attempts.Enqueue(context.DnsEndPoint.Host);
                // 第三次连接属于调用方取消的请求。连接开始后才取消，结果不受机器快慢影响。
                if (attempts.Count == 3) stop.Cancel();
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException();
            }
        });
        using var client = Client(host);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/"));
        Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" }, attempts.Order());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/", stop.Token));
        Assert.Equal(3, attempts.Count);
    }

    /// <summary>不能用作主机名的服务名在注册时报告，忘记连接 Orbit 时给出明确提示。</summary>
    [Fact]
    public void RejectsInvalidSetup()
    {
        var services = new ServiceCollection();
        var client = services.AddHttpClient("orders");
        foreach (var name in new[] { "order service", "orders:80", "orders/v1", "a@b" })
            Assert.Throws<ArgumentException>(() => client.AddOrbitDiscovery(name));
        client.AddOrbitDiscovery("orders");
        using var root = services.BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(() => root.GetRequiredService<IHttpClientFactory>().CreateClient("orders"));
        Assert.Contains("AddOrbit", error.Message);
    }
}
