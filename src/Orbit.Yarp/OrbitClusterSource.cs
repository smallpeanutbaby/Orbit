using System.Globalization;
using Orbit.Client.Services;
using Yarp.ReverseProxy.Configuration;

namespace Orbit.Yarp;

/// <summary>每个实例管理一个 YARP 集群的不可变快照，仅由该集群的订阅任务写入。</summary>
internal sealed class OrbitClusterSource : IProxyConfigProvider
{
    private readonly ClusterConfig _cluster;
    private readonly string _scheme;
    private readonly InMemoryConfigProvider _provider;

    internal OrbitServiceTarget Target { get; }
    internal string ClusterId => _cluster.ClusterId;

    internal OrbitClusterSource(ClusterConfig cluster, OrbitServiceTarget target, string scheme)
    {
        _cluster = cluster;
        _scheme = scheme;
        Target = target;
        // 先声明空集群，YARP 可立即加载引用该集群的路由。首次快照抵达前不转发流量。
        _provider = new InMemoryConfigProvider([], [cluster with { Destinations = new Dictionary<string, DestinationConfig>() }]);
    }

    /// <summary>提供当前集群与变更令牌，路由由网关自己的配置源提供。</summary>
    public IProxyConfig GetConfig() => _provider.GetConfig();

    internal void Publish(IReadOnlyList<ServiceEndpoint> endpoints)
    {
        // 地址作为稳定的目标 ID。地址和权重都没有变化时避免重载 YARP。
        var previous = GetConfig().Clusters[0].Destinations!;
        // IPEndPoint.ToString 会保留 IPv6 地址的方括号，端口始终来自已校验的实例。
        var destinations = endpoints.ToDictionary(endpoint => endpoint.Address.ToString(), endpoint =>
            new DestinationConfig
            {
                Address = $"{_scheme}://{endpoint.Address}/",
                Metadata = new Dictionary<string, string>
                {
                    [OrbitWeighted.MetadataKey] = endpoint.Weight.ToString("R", CultureInfo.InvariantCulture)
                }
            }, StringComparer.Ordinal);
        if (previous.Count == destinations.Count && destinations.All(item =>
                previous.TryGetValue(item.Key, out var old) && item.Value.Equals(old))) return;
        _provider.Update([], [_cluster with { Destinations = destinations }]);
    }
}
