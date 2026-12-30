using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Ocelot.Configuration;
using Ocelot.Configuration.Builder;
using Ocelot.DependencyInjection;
using Ocelot.LoadBalancer.Errors;
using Ocelot.LoadBalancer.Interfaces;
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

    /// <summary>首帧前、范围不匹配及授权撤销后都应返回空列表。断线时沿用最后的地址，重连后加入新实例。</summary>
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

            // 使用 Ocelot 按类型名找到的策略。权重调整后立即按新比例选择。
            var route = new DownstreamRouteBuilder().WithServiceName("orders")
                .WithLoadBalancerOptions(new LoadBalancerOptions { Type = "OrbitWeighted" }).Build();
            var creator = Assert.Single(root.GetServices<ILoadBalancerCreator>(), item => item.Type == "OrbitWeighted");
            var balancer = creator.Create(route, provider).Data;
            await stream.SendAsync(ServiceFrames.Frame(("192.0.2.1", 9), ("192.0.2.2", 1)), limit.Token);
            await WaitForCount(provider, 2, limit.Token);
            var hits = 0;
            for (var i = 0; i < 20_000; i++)
            {
                var lease = await balancer.LeaseAsync(new DefaultHttpContext());
                if (lease.Data.DownstreamHost == "192.0.2.2") hits++;
            }
            Assert.InRange(hits, 1_500, 2_500);

            await stream.DisconnectAsync();
            while (stream.Calls < 2) await Task.Delay(10, limit.Token);
            Assert.Equal(2, (await provider.GetAsync()).Count);
            Assert.False((await balancer.LeaseAsync(new DefaultHttpContext())).IsError);
            await stream.SendAsync(ServiceFrames.Frame("192.0.2.9"), limit.Token);
            await WaitForCount(provider, 3, limit.Token);
            await stream.SendAsync("event: denied\ndata: {}\n\n", limit.Token);
            await WaitForCount(provider, 0, limit.Token);
            Assert.IsType<ServicesAreEmptyError>(Assert.Single((await balancer.LeaseAsync(new DefaultHttpContext())).Errors));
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
