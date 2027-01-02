using System.Net;
using Orbit.Client;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>通过可编程 HTTP 处理器模拟节点响应，断言客户端实际发出的请求、切换顺序和取消行为。</summary>
public sealed class OrbitClientTests
{
    private static readonly Uri First = new("https://one.local:8848");
    private static readonly Uri Second = new("https://two.local:8848");

    /// <summary>网关类错误后，下一次独立调用也优先访问成功节点。令牌仅属于单次请求。</summary>
    [Theory]
    [InlineData(502)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task GetFailsOverAndPrefersTheSuccessfulNode(int code)
    {
        var handler = new RecordingHandler(i => i == 1 ? (HttpStatusCode)code : HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, Second], "sample", "secret");

        await client.GetAsync("/api/v1/overview?namespaceId=dev");
        await client.GetAsync("/health");

        Assert.Equal(new[] { First.Host, Second.Host, Second.Host }, handler.Calls.Select(c => c.Uri.Host));
        Assert.Equal("?namespaceId=dev", handler.Calls[1].Uri.Query);
        Assert.All(handler.Calls, c => Assert.Equal("Basic c2FtcGxlOnNlY3JldA==", c.Auth));
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    /// <summary>被限流的写入没有执行，可以换一个节点。全部节点都限流时交给调用方处理。</summary>
    [Fact]
    public async Task SendsALimitedWriteToAnotherNode()
    {
        var handler = new RecordingHandler(i => i == 2 ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests)
        {
            JsonBody = _ => """{"namespaceId":"public","group":"DEFAULT_GROUP","key":"a","content":"1","format":"text","revision":1,"modifiedAt":1}"""
        };
        using var http = new HttpClient(handler);
        var configs = new OrbitClient(http, [First, Second]).Configs;
        await configs.PutAsync(new("a"), "1");
        Assert.Equal(new[] { First.Host, Second.Host }, handler.Calls.Select(c => c.Uri.Host));
        var error = await Assert.ThrowsAsync<OrbitException>(() => configs.PutAsync(new("a"), "1"));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(4, handler.Calls.Count);
    }

    /// <summary>业务错误和一般服务端错误直接交给调用方处理，并保留原始 HTTP 状态码。</summary>
    [Theory]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task PreservesNonRetryableStatus(int code)
    {
        var handler = new RecordingHandler(_ => (HttpStatusCode)code);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, Second]);
        var error = await Assert.ThrowsAsync<OrbitException>(() => client.GetAsync("/api/v1/overview"));
        Assert.Equal((HttpStatusCode)code, error.StatusCode);
        Assert.Single(handler.Calls);
    }

    /// <summary>保留业务错误详情供调用方处理，通用异常消息避免自动带出服务端返回的原文。</summary>
    [Fact]
    public async Task ErrorExposesProblemDetailsSeparately()
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.Conflict)
        {
            JsonBody = _ => """{"status":409,"detail":"配置已变更","code":"config_changed"}"""
        };
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First]);
        var error = await Assert.ThrowsAsync<OrbitException>(() => client.GetAsync("/api/v1/overview"));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Equal("配置已变更", error.Detail);
        Assert.DoesNotContain("配置已变更", error.Message);
        Assert.Equal(OrbitErrorCodes.ConfigChanged, error.Code);
        Assert.Contains("config_changed", error.Message);
    }

    /// <summary>旧版服务端和代理的响应没有错误码。格式不符的内容不能进入异常消息和日志。</summary>
    [Theory]
    [InlineData("""{"status":409,"detail":"冲突"}""")]
    [InlineData("""{"code":409}""")]
    [InlineData("""{"code":""}""")]
    [InlineData("""{"code":"token=secret\nsecond line"}""")]
    [InlineData("""["config_changed"]""")]
    [InlineData("<html>Conflict</html>")]
    public async Task IgnoresMissingOrMalformedCodes(string body)
    {
        using var http = new HttpClient(new RecordingHandler(_ => HttpStatusCode.Conflict) { JsonBody = _ => body });
        var error = await Assert.ThrowsAsync<OrbitException>(() => new OrbitClient(http, [First]).GetAsync("/api/v1/overview"));
        Assert.Null(error.Code);
        Assert.Equal("Orbit HTTP 409", error.Message);
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
    }

    /// <summary>重复地址不能增加尝试次数。全部失败时返回最后一个节点的异常。</summary>
    [Fact]
    public async Task VisitsEachDistinctEndpointAtMostOnce()
    {
        var handler = new RecordingHandler(i => i == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.GatewayTimeout);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, First, Second]);
        var error = await Assert.ThrowsAsync<OrbitException>(() => client.GetAsync("/health"));
        Assert.Equal(HttpStatusCode.GatewayTimeout, error.StatusCode);
        Assert.Equal(new[] { First.Host, Second.Host }, handler.Calls.Select(c => c.Uri.Host));
    }

    /// <summary>在首个请求执行中取消整次调用，验证客户端能区分调用方取消与单次超时。</summary>
    [Fact]
    public async Task CallerCancellationStopsFailover()
    {
        using var source = new CancellationTokenSource();
        var handler = new RecordingHandler(_ =>
        {
            source.Cancel();
            throw new OperationCanceledException(source.Token);
        });
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, Second]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/health", source.Token));
        Assert.Single(handler.Calls);
    }

    /// <summary>地址解析存在歧义的请求必须在进入处理器之前被拒绝，避免令牌被发送到其他地址。</summary>
    [Theory]
    [InlineData("https://outside.local/")]
    [InlineData("//outside.local/")]
    [InlineData("/\\outside.local")]
    [InlineData("/%2Foutside.local")]
    [InlineData("/api/../health")]
    public async Task RejectsAmbiguousPathsBeforeSendingAuthorization(string path)
    {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First], "sample", "secret");
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetAsync(path));
        Assert.Empty(handler.Calls);
    }

    /// <summary>构造时拒绝空节点列表、非 HTTP 协议、内嵌凭据和附带子路径的根地址，以及只填了一半的账号密码。</summary>
    [Fact]
    public void RequiresNonemptyHttpOriginsWithoutCredentialsOrPaths()
    {
        using var http = new HttpClient(new RecordingHandler(_ => HttpStatusCode.OK));
        Assert.Throws<ArgumentException>(() => new OrbitClient(http, []));
        Assert.Throws<ArgumentException>(() => new OrbitClient(http, [new("ftp://one.local")]));
        Assert.Throws<ArgumentException>(() => new OrbitClient(http, [new("https://user@one.local")]));
        Assert.Throws<ArgumentException>(() => new OrbitClient(http, [new("https://one.local/api")]));
        Assert.Throws<ArgumentException>("password", () => new OrbitClient(http, [First], "orders-api"));
        Assert.Throws<ArgumentException>("username", () => new OrbitClient(http, [First], password: "secret"));
    }

    /// <summary>
    /// 配置和实例的读取平时可以由节点内存响应。写入和收到变更通知后的 2 秒内要求当前内容，
    /// 否则可能从还没有发现变更的节点读到旧内容。续约不改变内容，其他接口不声明。
    /// </summary>
    [Fact]
    public async Task ReadsAcceptRecentContentExceptRightAfterAChange()
    {
        const string config = """{"namespaceId":"public","group":"DEFAULT_GROUP","key":"orders","format":"text","content":"a","revision":2,"modifiedAt":1}""";
        var body = config;
        var handler = new RecordingHandler(_ => HttpStatusCode.OK) { JsonBody = _ => body };
        using var http = new HttpClient(handler);
        var client = new OrbitClient(http, [First, Second]);

        async Task<string?> Declared()
        {
            body = config;
            await client.Configs.GetAsync(new("orders"));
            body = """{"items":[],"protected":false}""";
            await client.Services.DiscoverAsync("orders");
            Assert.Equal(handler.Calls[^2].CacheControl, handler.Calls[^1].CacheControl);
            return handler.Calls[^1].CacheControl;
        }

        Assert.Equal("max-age=1", await Declared());
        body = """{"intervalMs":5000}""";
        await client.Services.HeartbeatAsync(new("orders", "10.0.0.1", 80));
        body = """{"changes":[]}""";
        await client.Configs.WatchAsync([new(new("orders"), 2)], timeoutMs: 0);
        await client.GetAsync("/api/v1/overview");
        Assert.Null(handler.Calls[^1].CacheControl);
        Assert.Equal("max-age=1", await Declared());

        body = config;
        await client.Configs.PutAsync(new("orders"), "a");
        Assert.Null(handler.Calls[^1].CacheControl);
        Assert.Null(await Declared());
        await Task.Delay(2100);
        Assert.Equal("max-age=1", await Declared());

        body = """{"changes":[{"namespaceId":"public","group":"DEFAULT_GROUP","key":"orders","revision":3,"deleted":false}]}""";
        await client.Configs.WatchAsync([new(new("orders"), 2)], timeoutMs: 0);
        Assert.Null(await Declared());
    }
}
