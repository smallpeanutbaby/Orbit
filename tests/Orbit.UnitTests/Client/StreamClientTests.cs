using System.IO.Compression;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Client;

/// <summary>使用内存 SSE 响应验证断线、节点选择、灰度标识、授权失效与协议校验。</summary>
public sealed class StreamClientTests
{
    private static readonly Uri[] Nodes = [new("https://one.local"), new("https://two.local")];

    private sealed class Frames(Func<int, string> next) : HttpMessageHandler
    {
        internal List<RecordedRequest> Calls { get; } = [];
        internal Func<int, int> Status { get; init; } = _ => 200;
        // 返回空时按事件流响应。
        internal Func<HttpRequestMessage, string?> Reply { get; init; } = _ => null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Reply(request) is { } json)
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            Calls.Add(new(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), null,
                request.Headers.Accept.Single().MediaType));
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)Status(Calls.Count))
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
        var client = new OrbitClient(http, Nodes, "sample", "secret", clientId: "gray 1", appId: "sales-web",
            labels: new Dictionary<string, string> { ["region"] = "hz", ["env"] = "测试" });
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
            Assert.Equal("Basic c2FtcGxlOnNlY3JldA==", call.Auth);
            Assert.Equal("text/event-stream", call.MediaType);
            Assert.Equal("/api/v1/configs/stream", call.Uri.AbsolutePath);
            Assert.Contains("appId=sales-web", call.Uri.Query);
            Assert.Contains("clientId=gray%201", call.Uri.Query);
            // 标签按名称排序，写入顺序不影响请求和本地快照。
            Assert.Contains("labels=" + Uri.EscapeDataString("env=测试,region=hz"), call.Uri.AbsoluteUri);
        });
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => iter.MoveNextAsync().AsTask());
        Assert.Equal(2, frames.Calls.Count);
    }

    /// <summary>节点随心跳发送重连时间后，客户端不等连接断开就改连其他节点，也不按断线退避。</summary>
    [Fact]
    public async Task MovesToAnotherNodeWhenTheServerAsks()
    {
        Uri[] nodes = [.. Nodes, new("https://three.local")];
        var hosts = new HashSet<string>();
        for (var round = 0; round < 12; round++)
        {
            var frames = new Frames(i => i == 1 ? Change(30) + "retry: 0\nevent: ping\ndata: {}\n\n" + Change(99) : Change(31));
            using var http = new HttpClient(frames);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var iter = new OrbitClient(http, nodes).Configs.StreamAsync(new("orders"), stop.Token).GetAsyncEnumerator();
            var started = Environment.TickCount64;
            foreach (var revision in new long[] { 30, 31 })
            {
                Assert.True(await iter.MoveNextAsync());
                Assert.Equal(revision, iter.Current.Revision);
            }
            Assert.True(Environment.TickCount64 - started < 90, "按断线退避等待了");
            Assert.Equal("one.local", frames.Calls[0].Uri.Host);
            hosts.Add(frames.Calls[1].Uri.Host);
        }
        // 随机选择其他节点，不会全部集中到列表中的下一个。
        Assert.Equal(["three.local", "two.local"], hosts.Order());
    }

    /// <summary>压缩的事件流在连接结束之前就能逐个交付，没有结尾校验的连接按普通断线处理。</summary>
    [Fact]
    public async Task ReadsCompressedEventsAsTheyArrive()
    {
        var pipes = new[] { new Pipe(), new Pipe() };
        var calls = 0;
        using var http = new HttpClient(new Streams(request =>
        {
            Assert.Equal("gzip", Assert.Single(request.Headers.AcceptEncoding).Value);
            return pipes[calls++].Reader.AsStream();
        }));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var iter = new OrbitClient(http, Nodes).Configs.StreamAsync(new("orders"), stop.Token).GetAsyncEnumerator();
        foreach (var (pipe, revisions) in pipes.Zip(new long[][] { [30, 31], [32] }))
        {
            await using var output = pipe.Writer.AsStream();
            var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
            foreach (var revision in revisions)
            {
                await gzip.WriteAsync(Encoding.UTF8.GetBytes(Change(revision)));
                await gzip.FlushAsync();
                Assert.True(await iter.MoveNextAsync());
                Assert.Equal(revision, iter.Current.Revision);
            }
        }
        Assert.Equal(2, calls);
    }

    private sealed class Streams(Func<HttpRequestMessage, Stream> open) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = new StreamContent(open(request));
            content.Headers.ContentType = new("text/event-stream");
            content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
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

    private static string Item(string ip, double weight = 1) =>
        "{\"namespaceId\":\"public\",\"group\":\"DEFAULT_GROUP\",\"service\":\"orders\",\"zone\":\"a\",\"ip\":\"" + ip +
        "\",\"port\":80,\"weight\":" + weight + ",\"enabled\":true,\"healthy\":true,\"ephemeral\":true,\"metadata\":{}," +
        "\"lastBeat\":1,\"stateTag\":\"" + ip + weight + "\"}";

    private static string Full(params string[] items) => "event: service\ndata: {\"items\":[" + string.Join(',', items) + "]}\n\n";

    private static string Delta(string[] updated, string[] removed, int total) =>
        "event: service-changes\ndata: {\"updated\":[" + string.Join(',', updated) + "],\"removed\":[" +
        string.Join(',', removed.Select(ip => "{\"zone\":\"a\",\"ip\":\"" + ip + "\",\"port\":80}")) +
        "],\"total\":" + total + "}\n\n";

    /// <summary>SDK 请求增量，每次仍交付排好序的完整列表。服务端随时可以改为推送全量。</summary>
    [Fact]
    public async Task AppliesIncrementalChanges()
    {
        var frames = new Frames(_ => Full(Item("10.0.0.2"), Item("10.0.0.3"), Item("10.0.0.4")) +
            Delta([Item("10.0.0.1"), Item("10.0.0.3", 5)], ["10.0.0.4"], 3) + Delta([], ["10.0.0.2"], 2) + Full(Item("10.0.0.9")));
        using var http = new HttpClient(frames);
        await using var iter = new OrbitClient(http, Nodes).Services.StreamAsync("orders").GetAsyncEnumerator();
        foreach (var expected in new[]
        {
            "10.0.0.2=1 10.0.0.3=1 10.0.0.4=1", "10.0.0.1=1 10.0.0.2=1 10.0.0.3=5", "10.0.0.1=1 10.0.0.3=5", "10.0.0.9=1"
        })
        {
            Assert.True(await iter.MoveNextAsync());
            Assert.False(iter.Current.IsStale);
            Assert.Equal(expected, string.Join(' ', iter.Current.Value.Select(item => $"{item.Ip}={item.Weight}")));
        }
        Assert.Contains("incremental=true", Assert.Single(frames.Calls).Uri.Query);
    }

    /// <summary>增量与本地列表对不上时不能继续路由，按断线处理并从新连接取得全量。</summary>
    [Fact]
    public async Task ReconnectsWhenAnIncrementDoesNotMatch()
    {
        var frames = new Frames(i => i == 1 ? Full(Item("10.0.0.1")) + Delta([Item("10.0.0.2")], [], 3) : Full(Item("10.0.0.5")));
        using var http = new HttpClient(frames);
        await using var iter = new OrbitClient(http, Nodes).Services.StreamAsync("orders").GetAsyncEnumerator();
        foreach (var (stale, ip) in new[] { (false, "10.0.0.1"), (true, null), (false, "10.0.0.5") })
        {
            Assert.True(await iter.MoveNextAsync());
            Assert.Equal(stale, iter.Current.IsStale);
            Assert.Equal(ip, iter.Current.Value.SingleOrDefault()?.Ip);
        }
        Assert.Equal(2, frames.Calls.Count);
    }

    /// <summary>重连后的首个事件必须是全量，不能把增量应用到断线前的旧列表。</summary>
    [Fact]
    public async Task RequiresAFullListOnEachConnection()
    {
        var frames = new Frames(i => i == 1 ? Full(Item("10.0.0.1")) : Delta([Item("10.0.0.2")], [], 2));
        using var http = new HttpClient(frames);
        await using var iter = new OrbitClient(http, Nodes).Services.StreamAsync("orders").GetAsyncEnumerator();
        Assert.True(await iter.MoveNextAsync());
        Assert.True(await iter.MoveNextAsync());
        Assert.True(iter.Current.IsStale);
        await Assert.ThrowsAsync<InvalidDataException>(() => iter.MoveNextAsync().AsTask());
    }

    /// <summary>节点的长连接数量达到上限时，立即改用其他节点，不经过断线。</summary>
    [Fact]
    public async Task ConnectsToAnotherNodeWhenOneIsFull()
    {
        var frames = new Frames(_ => "event: service\ndata: {\"items\":[]}\n\n") { Status = i => i == 1 ? 429 : 200 };
        using var http = new HttpClient(frames);
        await using var routes = new OrbitClient(http, Nodes).Services.StreamAsync("orders").GetAsyncEnumerator();
        Assert.True(await routes.MoveNextAsync());
        Assert.False(routes.Current.IsStale);
        Assert.Equal(new[] { "one.local", "two.local" }, frames.Calls.Select(c => c.Uri.Host));
    }

    /// <summary>停机或服务端内部错误只中断一次连接。换节点重连，服务订阅期间先停止分配流量。</summary>
    [Theory]
    [InlineData(408)]
    [InlineData(499)]
    [InlineData(500)]
    public async Task ReconnectsOnAnotherNodeAfterServerErrors(int status)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var configs = new Frames(_ => Change(7)) { Status = i => i == 1 ? status : 200 };
        using var configHttp = new HttpClient(configs);
        await using var changes = new OrbitClient(configHttp, Nodes).Configs
            .StreamAsync(new("orders"), stop.Token).GetAsyncEnumerator();
        Assert.True(await changes.MoveNextAsync());
        Assert.Equal(7, changes.Current.Revision);
        Assert.Equal(new[] { "one.local", "two.local" }, configs.Calls.Select(c => c.Uri.Host));

        var services = new Frames(_ => "event: service\ndata: {\"items\":[]}\n\n") { Status = i => i == 1 ? status : 200 };
        using var serviceHttp = new HttpClient(services);
        await using var routes = new OrbitClient(serviceHttp, Nodes).Services
            .StreamAsync("orders", ct: stop.Token).GetAsyncEnumerator();
        foreach (var stale in new[] { true, false })
        {
            Assert.True(await routes.MoveNextAsync());
            Assert.Equal(stale, routes.Current.IsStale);
        }
        Assert.Equal(new[] { "one.local", "two.local" }, services.Calls.Select(c => c.Uri.Host));
    }

    private static string Of(string service, string frame) => frame.Replace("data: {", "data: {\"service\":\"" + service + "\",")
        .Replace("\"service\":\"orders\"", "\"service\":\"" + service + "\"");

    private static string Names(params string[] names) =>
        "event: services\ndata: {\"names\":[" + string.Join(',', names.Select(name => "\"" + name + "\"")) + "]}\n\n";

    /// <summary>名称列表到达后才交付首份结果。之后每个服务分别更新，没有变化的服务沿用原来的列表，新增的服务只通知一次。</summary>
    [Fact]
    public async Task FollowsServicesThatMatchAPattern()
    {
        var frames = new Frames(i => i == 1
            ? Of("order-a", Full(Item("10.0.0.1"))) + Of("order-b", Full()) + Names("order-a", "order-b") +
              Of("order-b", Delta([Item("10.0.0.2")], [], 1)) + Of("order-c", Full(Item("10.0.0.3"))) +
              Names("order-a", "order-b", "order-c") + Names("order-b", "order-c")
            : Names());
        using var http = new HttpClient(frames);
        var services = new OrbitClient(http, Nodes, appId: "shop").Services;
        await using var iter = services.StreamPatternAsync("order-*", zones: ["a", "b"]).GetAsyncEnumerator();
        IReadOnlyList<ServiceInstance>? kept = null;
        foreach (var expected in new[]
        {
            "order-a=10.0.0.1 order-b=", "order-a=10.0.0.1 order-b=10.0.0.2", "order-a=10.0.0.1 order-b=10.0.0.2 order-c=10.0.0.3",
            "order-b=10.0.0.2 order-c=10.0.0.3"
        })
        {
            Assert.True(await iter.MoveNextAsync());
            Assert.False(iter.Current.IsStale);
            Assert.Equal(expected, string.Join(' ', iter.Current.Value.Select(item => item.Key + "=" + item.Value.SingleOrDefault()?.Ip)));
            if (!iter.Current.Value.TryGetValue("order-a", out var list)) continue;
            Assert.Same(kept ??= list, list);
        }
        foreach (var stale in new[] { true, false })
        {
            Assert.True(await iter.MoveNextAsync());
            Assert.Equal(stale, iter.Current.IsStale);
            Assert.Empty(iter.Current.Value);
        }
        Assert.Contains("pattern=order-%2A&zones=a%2Cb&availableOnly=true&incremental=true&appId=shop", frames.Calls[0].Uri.Query);
        Assert.Equal("two.local", frames.Calls[1].Uri.Host);
        await Assert.ThrowsAsync<ArgumentException>(() => services.StreamPatternAsync("orders").GetAsyncEnumerator().MoveNextAsync().AsTask());
    }

    /// <summary>推空保护逐个服务生效，一个服务消失不影响其他服务的更新。</summary>
    [Fact]
    public async Task ProtectsEachServiceThatMatchesAPattern()
    {
        using var http = new HttpClient(new Frames(_ => Of("order-a", Full(Item("10.0.0.1"))) + Of("order-b", Full(Item("10.0.0.2"))) +
            Names("order-a", "order-b") + Names("order-b") + Of("order-b", Full(Item("10.0.0.3"))) +
            Of("order-a", Full(Item("10.0.0.4"))) + Names("order-a", "order-b")));
        await using var iter = new OrbitClient(http, Nodes) { EmptyProtection = true }.Services.StreamPatternAsync("order-*").GetAsyncEnumerator();
        foreach (var (expected, kept) in new[]
        {
            ("10.0.0.1 10.0.0.2", false), ("10.0.0.1 10.0.0.2", true), ("10.0.0.1 10.0.0.3", true), ("10.0.0.4 10.0.0.3", false)
        })
        {
            Assert.True(await iter.MoveNextAsync());
            Assert.Equal(expected, string.Join(' ', iter.Current.Value.OrderBy(item => item.Key).Select(item => item.Value.Single().Ip)));
            Assert.Equal(kept, iter.Current.IsProtected);
        }
    }

    /// <summary>名称列表提到没有推送过的服务，或者实例属于其他服务时，不能继续使用这条连接。</summary>
    [Fact]
    public async Task RejectsInconsistentPatternFrames()
    {
        foreach (var text in new[] { Names("order-a"), Of("order-a", Delta([], [], 0)), Full(), Of("order-a", Full(Item("10.0.0.1").Replace("DEFAULT_GROUP", "other"))) })
        {
            using var http = new HttpClient(new Frames(_ => text));
            await using var iter = new OrbitClient(http, Nodes).Services.StreamPatternAsync("order-*").GetAsyncEnumerator();
            await Assert.ThrowsAsync<InvalidDataException>(() => iter.MoveNextAsync().AsTask());
        }
    }

    private static string Keys(params (string Key, long Revision)[] items) =>
        "event: configs\ndata: {\"namespaceId\":\"public\",\"group\":\"DEFAULT_GROUP\",\"items\":[" +
        string.Join(',', items.Select(item => "{\"key\":\"" + item.Key + "\",\"revision\":" + item.Revision + "}")) + "]}\n\n";

    /// <summary>首批列出全部配置，重连后只返回期间发生的变化，包括断线时被删除的配置。</summary>
    [Fact]
    public async Task FollowsConfigsThatMatchAPattern()
    {
        var frames = new Frames(i => i switch
        {
            1 => Keys() + Change(3, "app-a") + Change(4, "app-b") + Change(4, "app-b"),
            2 => Keys(("app-b", 4), ("app-c", 5)) + Change(0, "app-b"),
            _ => Keys(("app-c", 5)) + Change(6, "app-c")
        });
        using var http = new HttpClient(frames);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var configs = new OrbitClient(http, Nodes, clientId: "web-1").Configs;
        await using var iter = configs.StreamPatternAsync("app-*", ct: stop.Token).GetAsyncEnumerator();
        foreach (var expected in new[] { "", "app-a=3", "app-b=4", "app-a=0 app-c=5", "app-b=0", "app-c=6" })
        {
            Assert.True(await iter.MoveNextAsync());
            Assert.Equal(expected, string.Join(' ', iter.Current.Select(item => item.Key + "=" + item.Revision)));
            Assert.All(iter.Current, item => Assert.Equal(item.Revision == 0, item.Deleted));
        }
        Assert.All(frames.Calls, call => Assert.Contains("pattern=app-%2A&clientId=web-1", call.Uri.Query));
        await Assert.ThrowsAsync<ArgumentException>(() => configs.StreamPatternAsync("app").GetAsyncEnumerator().MoveNextAsync().AsTask());
    }

    /// <summary>请求无效、未认证、无权限或不存在时重试没有意义，立即交给调用方处理。</summary>
    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task StopsOnDefinitiveErrors(int status)
    {
        var frames = new Frames(_ => """{"code":"invalid_request","detail":"参数错误"}""") { Status = _ => status };
        using var http = new HttpClient(frames);
        await using var iter = new OrbitClient(http, Nodes).Configs.StreamAsync(new("orders")).GetAsyncEnumerator();
        var error = await Assert.ThrowsAsync<OrbitException>(() => iter.MoveNextAsync().AsTask());
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(OrbitErrorCodes.InvalidRequest, error.Code);
        Assert.Single(frames.Calls);
    }

    /// <summary>代理没有结束错误响应时，订阅仍会按状态码结束，不会一直等待错误正文。</summary>
    [Fact]
    public async Task ReportsStatusWhenErrorBodyNeverEnds()
    {
        using var http = new HttpClient(new StalledError());
        await using var iter = new OrbitClient(http, Nodes).Configs.StreamAsync(new("orders")).GetAsyncEnumerator();
        var error = await Assert.ThrowsAsync<OrbitException>(() => iter.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Null(error.Code);
    }

    private sealed class StalledError : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StreamContent(new Pipe().Reader.AsStream()) });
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
        Assert.Equal(OrbitErrorCodes.PermissionDenied, error.Code);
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

    /// <summary>通知和读取可能来自不同节点。收到通知后的读取要求当前内容，否则可能读到旧版本后不再收到通知。</summary>
    [Fact]
    public async Task ReadAfterANotificationAsksForCurrentContent()
    {
        var declared = new List<string?>();
        using var http = new HttpClient(new Frames(_ => Change(3))
        {
            Reply = request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/stream", StringComparison.Ordinal)) return null;
                declared.Add(request.Headers.CacheControl?.ToString());
                return """{"namespaceId":"public","group":"DEFAULT_GROUP","key":"orders","format":"text","content":"a","revision":3,"modifiedAt":1}""";
            }
        });
        var client = new OrbitClient(http, Nodes);
        await client.Configs.GetAsync(new("orders"));
        await using var iter = client.Configs.StreamAsync(new("orders")).GetAsyncEnumerator();
        Assert.True(await iter.MoveNextAsync());
        await client.Configs.GetAsync(new("orders"));
        Assert.Equal(["max-age=1", null], declared);
    }
}
