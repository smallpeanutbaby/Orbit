using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Ocelot.Configuration;
using Ocelot.Configuration.Builder;
using Ocelot.DependencyInjection;
using Ocelot.Logging;
using Ocelot.Middleware;
using Ocelot.Requester;
using Ocelot.ServiceDiscovery;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.Ocelot;

namespace Orbit.GatewayTests.Ocelot;

/// <summary>通过完整的 Ocelot 管道验证实例崩溃但租约未到期时的转发结果。</summary>
public sealed class OcelotFailoverTests : IAsyncLifetime
{
    private readonly ServiceFrames _registry = new();
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(30));
    private Instances _instances = null!;
    private WebApplication _gateway = null!;
    private HttpClient _http = null!;

    // 保留 Ocelot 创建的处理器，只替换建立连接的方法。
    private sealed class Pool(IDelegatingHandlerFactory handlers, IOcelotLoggerFactory loggers, Instances instances)
        : MessageInvokerPool(handlers, loggers)
    {
        protected override SocketsHttpHandler CreateHandler(DownstreamRoute route)
        {
            var handler = base.CreateHandler(route);
            handler.ConnectCallback = instances.ConnectAsync;
            return handler;
        }
    }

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

    private async Task StartAsync(string balancer, params (string Ip, double Weight)[] instances)
    {
        _gateway = Instances.Create(builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routes:0:UpstreamPathTemplate"] = "/orders/{rest}", ["Routes:0:UpstreamHttpMethod:0"] = "GET",
                ["Routes:0:UpstreamHttpMethod:1"] = "POST", ["Routes:0:DownstreamPathTemplate"] = "/orders/{rest}",
                ["Routes:0:DownstreamScheme"] = "http", ["Routes:0:ServiceName"] = "orders",
                ["Routes:0:LoadBalancerOptions:Type"] = balancer,
                ["GlobalConfiguration:ServiceDiscoveryProvider:Type"] = "OrbitDiscoveryProvider"
            });
            builder.Services.AddSingleton(new OrbitClient(new HttpClient(_registry), [new Uri("http://registry.local")]));
            builder.Services.AddOcelot(builder.Configuration).AddOrbitDiscovery(new OrbitServiceTarget("orders"));
            builder.Services.AddSingleton<IMessageInvokerPool>(services =>
                ActivatorUtilities.CreateInstance<Pool>(services, _instances));
        });
        await _gateway.UseOcelot();
        await _gateway.StartAsync(_limit.Token);
        _http = new HttpClient { BaseAddress = new Uri(_gateway.Urls.Single()) };
        await _registry.SendAsync(ServiceFrames.Frame(instances), _limit.Token);
        var provider = _gateway.Services.GetRequiredService<ServiceDiscoveryFinderDelegate>()(_gateway.Services,
            new ServiceProviderConfiguration { Type = "OrbitDiscoveryProvider" },
            new DownstreamRouteBuilder().WithServiceName("orders").Build());
        while ((await provider.GetAsync()).Count != instances.Length) await Task.Delay(10, _limit.Token);
    }

    private async Task<string> Post(string body)
    {
        using var reply = await _http.PostAsync("/orders/new", new StringContent(body), _limit.Token);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        return await reply.Content.ReadAsStringAsync(_limit.Token);
    }

    /// <summary>首个失败的请求换实例完成，正文不丢失。冷却期内不再连接故障实例，与负载均衡策略无关。</summary>
    [Theory]
    [InlineData("OrbitWeighted")]
    [InlineData("RoundRobin")]
    [InlineData("LeastConnection")]
    public async Task CompletesRequestsOnAnotherInstance(string balancer)
    {
        _instances.Crash("10.0.0.1");
        await StartAsync(balancer, ("10.0.0.1", 10_000), ("10.0.0.2", 0.001));
        for (var i = 0; i < 20; i++) Assert.Equal($"10.0.0.2 POST order-{i}", await Post($"order-{i}"));
        Assert.Single(_instances.Connects, ip => ip == "10.0.0.1");
    }

    /// <summary>重试次数有上限。全部实例都失败后，任何一个恢复都能立即使用，不必等冷却结束。</summary>
    [Fact]
    public async Task RecoversWithoutWaitingAfterTotalOutage()
    {
        var ips = Enumerable.Range(1, 5).Select(i => $"10.0.0.{i}").ToArray();
        _instances.Crash(ips);
        await StartAsync("OrbitWeighted", ips.Select(ip => (ip, 1d)).ToArray());
        for (var i = 0; i < 5; i++)
        {
            _instances.Connects.Clear();
            using var reply = await _http.GetAsync("/orders/new", _limit.Token);
            Assert.Equal(HttpStatusCode.BadGateway, reply.StatusCode);
            Assert.InRange(_instances.Connects.Count, 1, 3);
            Assert.Equal(_instances.Connects.Count, _instances.Connects.Distinct().Count());
        }
        _instances.Restart();
        Assert.EndsWith("POST back", await Post("back"));
    }

    /// <summary>机器断电时连接没有响应。等待约 3 秒后换实例，不会一直等到路由超时。</summary>
    [Fact]
    public async Task LimitsConnectTime()
    {
        _instances.Silent["10.0.0.1"] = true;
        await StartAsync("OrbitWeighted", ("10.0.0.1", 10_000), ("10.0.0.2", 0.001));
        var started = DateTime.UtcNow;
        Assert.Equal("10.0.0.2 POST order", await Post("order"));
        Assert.InRange((DateTime.UtcNow - started).TotalSeconds, 2, 10);
    }
}
