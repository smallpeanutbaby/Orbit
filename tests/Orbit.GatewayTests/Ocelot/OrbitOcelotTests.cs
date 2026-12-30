using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Ocelot.Configuration;
using Ocelot.Configuration.Builder;
using Ocelot.DependencyInjection;
using Ocelot.ServiceDiscovery;
using Ocelot.ServiceDiscovery.Providers;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.Ocelot;

namespace Orbit.GatewayTests.Ocelot;

/// <summary>用 Ocelot 实际发现委托读取 SDK 的内存订阅，验证目标隔离与请求路径不访问注册中心。</summary>
public sealed class OrbitOcelotTests
{
    /// <summary>同名目标会让路由无法唯一确定环境。拒绝在启动时互相覆盖。</summary>
    [Fact]
    public void RejectsMissingOrAmbiguousBindings()
    {
        var builder = new ServiceCollection().AddOcelot(new ConfigurationBuilder().Build());
        Assert.Throws<ArgumentException>(() => builder.AddOrbitDiscovery());
        var orders = new OrbitServiceTarget("orders", "production");
        Assert.Throws<ArgumentException>(() => builder.AddOrbitDiscovery(orders, new OrbitServiceTarget("orders", "test")));
        Assert.Same(builder, builder.AddOrbitDiscovery(orders));
        Assert.Throws<InvalidOperationException>(() => builder.AddOrbitDiscovery(orders));
    }

    /// <summary>首帧前、范围不匹配及授权撤销后都应返回空列表，不能回退到上一次命中的地址。</summary>
    [Fact]
    public async Task SharesOneSubscriptionAcrossRequestsAndInvalidatesOnDenial()
    {
        var stream = new ServiceFrames();
        using var http = new HttpClient(stream);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new OrbitClient(http, [new Uri("http://registry.local")]));
        services.AddOcelot(new ConfigurationBuilder().Build()).AddOrbitDiscovery(new OrbitServiceTarget("orders"));
        await using var root = services.BuildServiceProvider();
        var find = root.GetRequiredService<ServiceDiscoveryFinderDelegate>();
        IServiceDiscoveryProvider Resolve(string name, string space = "", string type = "OrbitDiscoveryProvider") =>
            find(root, new ServiceProviderConfiguration { Type = type },
                new DownstreamRouteBuilder().WithServiceName(name).WithServiceNamespace(space).Build());

        // Ocelot 25 会核对具体提供程序的类型名，直接调用委托无法发现配置中的类型名错误。
        var factory = root.GetRequiredService<IServiceDiscoveryProviderFactory>();
        var resolved = factory.Get(new ServiceProviderConfiguration { Type = "OrbitDiscoveryProvider" },
            new DownstreamRouteBuilder().WithServiceName("orders").Build());
        Assert.False(resolved.IsError);
        var provider = resolved.Data;
        Assert.Same(Resolve("orders"), provider);
        Assert.Empty(await provider.GetAsync());
        var workers = root.GetServices<IHostedService>().ToArray();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var worker in workers) await worker.StartAsync(limit.Token);
        try
        {
            await stream.SendAsync(ServiceFrames.Frame("127.0.0.1", "::1"), limit.Token);
            await WaitForCount(provider, 2, limit.Token);
            var first = await provider.GetAsync();
            Assert.All(first, service =>
            {
                Assert.Equal("orders", service.Name);
                Assert.Equal(8080, service.HostAndPort.DownstreamPort);
            });
            Assert.Equal(new[] { "127.0.0.1", "::1" }, first.Select(service => service.HostAndPort.DownstreamHost));
            first.Clear();
            Assert.Equal(2, (await Resolve("orders", "public").GetAsync()).Count);
            Assert.Empty(await Resolve("orders", "staging").GetAsync());
            Assert.Empty(await Resolve("ORDERS").GetAsync());
            Assert.Empty(await Resolve("payments").GetAsync());
            Assert.Empty(await Resolve("orders", type: "Other").GetAsync());
            Assert.Equal(1, stream.Calls);

            await stream.SendAsync(ServiceFrames.Frame("192.0.2.1"), limit.Token);
            await WaitForCount(provider, 1, limit.Token);
            Assert.Equal("192.0.2.1", Assert.Single(await provider.GetAsync()).HostAndPort.DownstreamHost);
            await stream.SendAsync("event: denied\ndata: {}\n\n", limit.Token);
            await WaitForCount(provider, 0, limit.Token);
        }
        finally
        {
            foreach (var worker in workers.Reverse()) await worker.StopAsync(limit.Token);
            await stream.Writer.CompleteAsync();
        }
    }

    private static async Task WaitForCount(IServiceDiscoveryProvider provider, int count, CancellationToken ct)
    {
        while ((await provider.GetAsync()).Count != count) await Task.Delay(10, ct);
    }
}
