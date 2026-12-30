using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orbit.Client;
using Orbit.Client.Services;
using Orbit.Yarp;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.LoadBalancing;
using Yarp.ReverseProxy.Model;

namespace Orbit.GatewayTests.Yarp;

/// <summary>以真实 YARP 配置提供程序和内存 SSE 验证目标变更、路由隔离，以及断线与撤权的不同处理。</summary>
public sealed class OrbitYarpTests
{
    /// <summary>调用者必须明确指定服务。静态目标和非 HTTP(S) 协议在启动时拒绝。</summary>
    [Fact]
    public void RejectsAmbiguousClusterSettings()
    {
        var proxy = new ServiceCollection().AddReverseProxy();
        var target = new OrbitServiceTarget("orders");
        Assert.Throws<ArgumentException>(() => proxy.AddOrbitCluster(" ", target));
        Assert.Throws<ArgumentException>(() => proxy.AddOrbitCluster("orders", target, "ftp"));
        Assert.Throws<ArgumentException>(() => proxy.AddOrbitCluster(new ClusterConfig
        {
            ClusterId = "orders",
            Destinations = new Dictionary<string, DestinationConfig>
            {
                ["static"] = new() { Address = "http://127.0.0.1:8111/" }
            }
        }, target));
        proxy.AddOrbitCluster("orders", target);
        Assert.Throws<ArgumentException>(() => proxy.AddOrbitCluster("ORDERS", target));
    }

    /// <summary>同一网关可为多个 Orbit 服务声明独立集群，并保留独立来源的静态路由。</summary>
    [Fact]
    public void KeepsRoutesAndDiscoveredClustersSeparate()
    {
        var services = new ServiceCollection();
        services.AddReverseProxy()
            .LoadFromMemory([new RouteConfig { RouteId = "checkout", ClusterId = "orders" }], [])
            .AddOrbitCluster("orders", new OrbitServiceTarget("order-api"))
            .AddOrbitCluster("stock", new OrbitServiceTarget("inventory-api"));
        using var root = services.BuildServiceProvider();
        var snapshots = root.GetServices<IProxyConfigProvider>().Select(source => source.GetConfig()).ToList();
        Assert.Equal("checkout", Assert.Single(snapshots.SelectMany(snapshot => snapshot.Routes)).RouteId);
        var clusters = snapshots.SelectMany(snapshot => snapshot.Clusters).ToList();
        Assert.Equal(new[] { "orders", "stock" }, clusters.Select(cluster => cluster.ClusterId));
        Assert.All(clusters, cluster => Assert.Empty(cluster.Destinations!));
        using var otherHost = services.BuildServiceProvider();
        var other = otherHost.GetServices<IProxyConfigProvider>().SelectMany(source => source.GetConfig().Clusters);
        Assert.NotSame(clusters[0], other.First());
    }

    /// <summary>使用真正的 SSE 解析器消费完整快照，更新时保留网关策略，撤权时清空所有目标。</summary>
    [Fact]
    public async Task AppliesFullSnapshotsThenClearsDestinationsOnDenial()
    {
        var stream = new ServiceFrames();
        using var http = new HttpClient(stream);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new OrbitClient(http, [new Uri("http://registry.local")]));
        services.AddReverseProxy().AddOrbitCluster(
            new ClusterConfig { ClusterId = "sales", LoadBalancingPolicy = "RoundRobin" },
            new OrbitServiceTarget("orders"), "https");
        await using var root = services.BuildServiceProvider();
        var source = Assert.Single(root.GetServices<IProxyConfigProvider>());
        var workers = root.GetServices<IHostedService>().ToArray();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var worker in workers) await worker.StartAsync(limit.Token);
        try
        {
            var first = await Publish(stream, source, ServiceFrames.Frame("127.0.0.1", "::1"), limit.Token);
            Assert.Equal("RoundRobin", first.LoadBalancingPolicy);
            var addresses = first.Destinations!.Values.Select(destination => destination.Address);
            Assert.Equal(new[] { "https://127.0.0.1:8080/", "https://[::1]:8080/" },
                addresses.Order(StringComparer.Ordinal));

            var second = await Publish(stream, source, ServiceFrames.Frame("127.0.0.1"), limit.Token);
            Assert.Equal("https://127.0.0.1:8080/", Assert.Single(second.Destinations!).Value.Address);
            Assert.Equal(2, first.Destinations!.Count);

            // 只调整权重也要更新目标，权重策略从元数据读取新值。
            var weighted = await Publish(stream, source, ServiceFrames.Frame(("127.0.0.1", 2.5)), limit.Token);
            Assert.Equal("2.5", Assert.Single(weighted.Destinations!).Value.Metadata!["orbit.weight"]);

            // 注册中心断线时不改动目标。重连后立即加入新实例，尚未重新注册的旧实例先保留。
            await stream.DisconnectAsync();
            while (stream.Calls < 2) await Task.Delay(10, limit.Token);
            Assert.Same(weighted, Assert.Single(source.GetConfig().Clusters));
            var recovered = await Publish(stream, source, ServiceFrames.Frame("192.0.2.9"), limit.Token);
            Assert.Equal(new[] { "127.0.0.1:8080", "192.0.2.9:8080" }, recovered.Destinations!.Keys.Order(StringComparer.Ordinal));
            var denied = await Publish(stream, source, "event: denied\ndata: {}\n\n", limit.Token);
            Assert.Empty(denied.Destinations!);
        }
        finally
        {
            foreach (var worker in workers.Reverse()) await worker.StopAsync(limit.Token);
            await stream.Writer.CompleteAsync();
        }
    }

    /// <summary>按元数据中的权重分配请求，没有权重的静态目标按 1 计算。策略只注册一次，可供多个集群使用。</summary>
    [Fact]
    public void DistributesRequestsByWeight()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReverseProxy().AddOrbitCluster("orders", new OrbitServiceTarget("orders"))
            .AddOrbitCluster("stock", new OrbitServiceTarget("stock"));
        using var root = services.BuildServiceProvider();
        var policy = Assert.Single(root.GetServices<ILoadBalancingPolicy>(), item => item.Name == OrbitYarpExtensions.WeightedPolicy);
        DestinationState Destination(string id, string? weight) => new(id, new DestinationModel(new DestinationConfig
        {
            Address = "http://127.0.0.1/",
            Metadata = weight is null ? null : new Dictionary<string, string> { ["orbit.weight"] = weight }
        }));
        var cluster = new ClusterState("orders");
        Assert.Null(policy.PickDestination(new DefaultHttpContext(), cluster, []));
        var candidates = new[] { Destination("heavy", "9"), Destination("static", null) };
        var hits = Enumerable.Range(0, 20_000)
            .Count(_ => policy.PickDestination(new DefaultHttpContext(), cluster, candidates)!.DestinationId == "static");
        Assert.InRange(hits, 1_500, 2_500);
    }

    // 按 YARP 的变更令牌推进测试，每次只写一帧，不依赖固定等待时间。
    private static async Task<ClusterConfig> Publish(ServiceFrames stream, IProxyConfigProvider source,
        string frame, CancellationToken ct)
    {
        var change = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = source.GetConfig().ChangeToken.RegisterChangeCallback(_ => change.TrySetResult(), null);
        await stream.SendAsync(frame, ct);
        await change.Task.WaitAsync(ct);
        return Assert.Single(source.GetConfig().Clusters);
    }
}
