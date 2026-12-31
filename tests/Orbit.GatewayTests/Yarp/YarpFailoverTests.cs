using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.Yarp;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace Orbit.GatewayTests.Yarp;

/// <summary>通过完整的 YARP 管道验证实例崩溃但租约未到期时的转发结果。</summary>
public sealed class YarpFailoverTests : IAsyncLifetime
{
    private readonly ServiceFrames _registry = new();
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(30));
    private Instances _instances = null!;
    private WebApplication _gateway = null!;
    private HttpClient _http = null!;

    /// <summary>启动业务实例。</summary>
    public async Task InitializeAsync() => _instances = await Instances.StartAsync();

    /// <summary>先停网关，再停注册中心和业务实例。</summary>
    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_gateway is not null) await _gateway.DisposeAsync();
        await _registry.Writer.CompleteAsync();
        await _instances.DisposeAsync();
        _limit.Dispose();
    }

    private async Task StartAsync(ClusterConfig cluster, params (string Ip, double Weight)[] instances)
    {
        _gateway = Instances.Create(builder =>
        {
            builder.Services.AddSingleton(new OrbitClient(new HttpClient(_registry), [new Uri("http://registry.local")]));
            builder.Services.AddReverseProxy()
                .LoadFromMemory(
                    [new() { RouteId = "orders", ClusterId = cluster.ClusterId, Match = new() { Path = "/orders/{**rest}" } },
                     new() { RouteId = "static", ClusterId = "static", Match = new() { Path = "/static/{**rest}" } }],
                    [new() { ClusterId = "static", Destinations = new Dictionary<string, DestinationConfig>
                    {
                        ["10.0.0.1:8080"] = new() { Address = "http://10.0.0.1:8080/" }
                    } }])
                .AddOrbitCluster(cluster, new OrbitServiceTarget("orders"))
                // 应用可以在接入 Orbit 之后继续定制连接。
                .ConfigureHttpClient((_, handler) => handler.ConnectCallback = _instances.ConnectAsync);
        });
        _gateway.MapReverseProxy();
        await _gateway.StartAsync(_limit.Token);
        _http = new HttpClient { BaseAddress = new Uri(_gateway.Urls.Single()) };
        await _registry.SendAsync(ServiceFrames.Frame(instances), _limit.Token);
        // YARP 异步应用新配置，确认已经能转发后再开始计数。
        while ((await _http.GetAsync("/orders/", _limit.Token)).StatusCode == HttpStatusCode.ServiceUnavailable)
            await Task.Delay(10, _limit.Token);
        _instances.Connects.Clear();
    }

    private async Task<string> Post(string body)
    {
        using var reply = await _http.PostAsync("/orders/", new StringContent(body), _limit.Token);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        return await reply.Content.ReadAsStringAsync(_limit.Token);
    }

    /// <summary>首个失败的请求换实例完成，正文不丢失。之后的请求不再连接故障实例。</summary>
    [Fact]
    public async Task CompletesRequestsOnAnotherInstance()
    {
        _instances.Crash("10.0.0.1");
        await StartAsync(new() { ClusterId = "sales", LoadBalancingPolicy = OrbitYarpExtensions.WeightedPolicy },
            ("10.0.0.1", 10_000), ("10.0.0.2", 0.001));
        for (var i = 0; i < 20; i++) Assert.Equal($"10.0.0.2 POST order-{i}", await Post($"order-{i}"));
        // 启动时的探测请求已经标记了故障实例。
        Assert.DoesNotContain("10.0.0.1", _instances.Connects);

        // 静态集群不属于 Orbit，保持 YARP 原有行为。
        Assert.Equal(HttpStatusCode.BadGateway, (await _http.GetAsync("/static/", _limit.Token)).StatusCode);
        Assert.Single(_instances.Connects, ip => ip == "10.0.0.1");
    }

    /// <summary>重试次数有上限。全部实例都失败后，任何一个恢复都能立即使用，不必等冷却结束。</summary>
    [Fact]
    public async Task RecoversWithoutWaitingAfterTotalOutage()
    {
        var ips = Enumerable.Range(1, 5).Select(i => $"10.0.0.{i}").ToArray();
        await StartAsync(new() { ClusterId = "sales" }, ips.Select(ip => (ip, 1d)).ToArray());
        _instances.Crash(ips);
        for (var i = 0; i < 5; i++)
        {
            _instances.Connects.Clear();
            using var reply = await _http.GetAsync("/orders/", _limit.Token);
            Assert.Equal(HttpStatusCode.BadGateway, reply.StatusCode);
            Assert.InRange(_instances.Connects.Count, 1, 3);
            Assert.Equal(_instances.Connects.Count, _instances.Connects.Distinct().Count());
        }
        _instances.Restart();
        Assert.EndsWith("POST back", await Post("back"));
    }

    /// <summary>会话绑定的实例崩溃后改由其他实例处理。策略要求留在原实例时不换。</summary>
    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData("Return503Error", HttpStatusCode.BadGateway)]
    public async Task FollowsSessionAffinityPolicy(string? failurePolicy, HttpStatusCode expected)
    {
        await StartAsync(new()
        {
            ClusterId = "sales",
            SessionAffinity = new() { Enabled = true, AffinityKeyName = "sid", FailurePolicy = failurePolicy }
        }, ("10.0.0.1", 1), ("10.0.0.2", 1));
        var owner = (await Post("first")).Split(' ')[0];
        Assert.StartsWith(owner, await Post("again"));
        _instances.Crash(owner);
        using var reply = await _http.PostAsync("/orders/", new StringContent("moved"), _limit.Token);
        Assert.Equal(expected, reply.StatusCode);
        if (expected == HttpStatusCode.OK) Assert.EndsWith("POST moved", await reply.Content.ReadAsStringAsync(_limit.Token));
    }

    /// <summary>机器断电时连接没有响应，Orbit 集群最多等 3 秒。静态集群和应用自己的连接设置不受影响。</summary>
    [Fact]
    public void ShortensConnectTimeoutForOrbitClustersOnly()
    {
        static TimeSpan Resolve(string clusterId, bool before = false, bool after = false)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            var proxy = services.AddReverseProxy();
            if (before) proxy.ConfigureHttpClient((_, handler) => handler.ConnectTimeout = TimeSpan.FromSeconds(7));
            proxy.AddOrbitCluster("sales", new OrbitServiceTarget("orders"));
            proxy.AddOrbitCluster("stock", new OrbitServiceTarget("stock"));
            if (after) proxy.ConfigureHttpClient((_, handler) => handler.ConnectTimeout = TimeSpan.FromSeconds(9));
            using var root = services.BuildServiceProvider();
            using var client = root.GetRequiredService<IForwarderHttpClientFactory>().CreateClient(new()
            {
                ClusterId = clusterId, NewConfig = HttpClientConfig.Empty
            });
            var handler = Inner(client);
            while (handler is DelegatingHandler outer) handler = outer.InnerHandler!;
            return Assert.IsType<SocketsHttpHandler>(handler).ConnectTimeout;
        }

        Assert.Equal(TimeSpan.FromSeconds(3), Resolve("sales"));
        Assert.Equal(TimeSpan.FromSeconds(3), Resolve("STOCK"));
        Assert.Equal(TimeSpan.FromSeconds(15), Resolve("static"));
        Assert.Equal(TimeSpan.FromSeconds(7), Resolve("sales", before: true));
        Assert.Equal(TimeSpan.FromSeconds(9), Resolve("sales", after: true));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handler")]
    private static extern ref HttpMessageHandler Inner(HttpMessageInvoker client);

    /// <summary>只补充缺省值。调用方自己的摘除策略和主动探测原样保留。</summary>
    [Fact]
    public void KeepsCallerHealthChecks()
    {
        static HealthCheckConfig Resolve(HealthCheckConfig? health)
        {
            var services = new ServiceCollection();
            services.AddReverseProxy().AddOrbitCluster(new ClusterConfig { ClusterId = "sales", HealthCheck = health },
                new OrbitServiceTarget("orders"));
            using var root = services.BuildServiceProvider();
            return Assert.Single(root.GetServices<IProxyConfigProvider>()).GetConfig().Clusters[0].HealthCheck!;
        }

        var added = Resolve(null);
        Assert.True(added.Passive!.Enabled);
        Assert.Equal("HealthyOrPanic", added.AvailableDestinationsPolicy);
        var active = Resolve(new() { Active = new() { Enabled = true } });
        Assert.True(active.Passive!.Enabled);
        Assert.Null(active.AvailableDestinationsPolicy);
        var custom = new HealthCheckConfig { Passive = new() { Enabled = false } };
        Assert.Equal(custom, Resolve(custom));
    }
}
