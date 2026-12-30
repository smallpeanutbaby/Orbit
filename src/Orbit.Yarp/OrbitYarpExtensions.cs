using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orbit.Client.Services;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.LoadBalancing;

namespace Orbit.Yarp;

/// <summary>配置由 Orbit 发现目标地址的 YARP 集群。路由、转换和授权策略由网关定义。</summary>
public static class OrbitYarpExtensions
{
    /// <summary>按实例权重分流的负载均衡策略名，用于 <see cref="ClusterConfig.LoadBalancingPolicy"/>。</summary>
    public const string WeightedPolicy = "OrbitWeighted";

    /// <summary>绑定一个 YARP 集群 ID 与一个 Orbit 服务。可多次调用，分别指定不同的集群。</summary>
    /// <param name="builder">已注册反向代理的构建器。调用方需在容器中注册单例 OrbitClient。</param>
    /// <param name="clusterId">路由引用的 YARP 集群 ID。</param>
    /// <param name="target">Orbit 服务及命名空间、分组和可用区范围。</param>
    /// <param name="scheme">网关访问业务实例的协议，限 http 或 https。</param>
    public static IReverseProxyBuilder AddOrbitCluster(this IReverseProxyBuilder builder,
        string clusterId, OrbitServiceTarget target, string scheme = "http") =>
        builder.AddOrbitCluster(new ClusterConfig { ClusterId = clusterId }, target, scheme);

    /// <summary>保留调用方的 YARP 集群策略，用 Orbit 订阅结果管理全部目标地址。</summary>
    /// <remarks>实例无法连接时最多换两个实例重试，并在 10 秒内避开故障实例。设置 HealthCheck.Passive 可改用其他摘除策略。
    /// 建立连接最多等待 3 秒，可用 ConfigureHttpClient 改为其他时限。</remarks>
    /// <param name="builder">反向代理构建器。</param>
    /// <param name="cluster">可指定负载均衡、健康检查等策略。目标地址必须留空。</param>
    /// <param name="target">要订阅的服务。</param>
    /// <param name="scheme">下游协议，由网关配置，不能被实例元数据覆盖。</param>
    public static IReverseProxyBuilder AddOrbitCluster(this IReverseProxyBuilder builder,
        ClusterConfig cluster, OrbitServiceTarget target, string scheme = "http")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(cluster);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(cluster.ClusterId, nameof(cluster));
        if (cluster.Destinations is { Count: > 0 })
            throw new ArgumentException("Orbit 集群不能同时指定静态目标地址。", nameof(cluster));
        if (scheme is not ("http" or "https"))
            throw new ArgumentException("下游地址只允许 http 或 https。", nameof(scheme));

        // YARP 按不区分大小写的 ID 查找集群。注册阶段拒绝同一网关内重复的 Orbit 绑定。
        if (builder.Services.Any(entry => entry.ServiceType == typeof(OrbitClusterSource)
            && entry.ServiceKey is string id && StringComparer.OrdinalIgnoreCase.Equals(id, cluster.ClusterId)))
            throw new ArgumentException($"YARP 集群 {cluster.ClusterId} 已绑定 Orbit 服务。", nameof(cluster));

        // 包装已注册的转发器，应用替换过的实现仍会使用。多个集群共用一个包装。
        if (builder.Services.All(entry => entry.ServiceType != typeof(OrbitClusterSource)))
        {
            var inner = builder.Services.Last(entry => entry.ServiceType == typeof(IHttpForwarder));
            builder.Services.AddSingleton<IHttpForwarder>(services => ActivatorUtilities.CreateInstance<FailoverForwarder>(services,
                inner.ImplementationInstance ?? inner.ImplementationFactory?.Invoke(services) ??
                ActivatorUtilities.CreateInstance(services, inner.ImplementationType!)));
            // 应用已经用 ConfigureHttpClient 或自己的工厂定制连接时，保留应用的设置。
            if (builder.Services.Last(entry => entry.ServiceType == typeof(IForwarderHttpClientFactory))
                    .ImplementationType == typeof(ForwarderHttpClientFactory))
                builder.Services.AddSingleton<IForwarderHttpClientFactory, OrbitHttpClientFactory>();
        }

        // 通过工厂保证每个宿主拥有自己的快照和变更令牌，工作进程只注册一次。
        builder.Services.AddKeyedSingleton<OrbitClusterSource>(cluster.ClusterId,
            (_, _) => new OrbitClusterSource(ConnectFailurePolicy.AddTo(cluster), target, scheme));
        builder.Services.AddSingleton<IProxyConfigProvider>(services =>
            services.GetRequiredKeyedService<OrbitClusterSource>(cluster.ClusterId));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoadBalancingPolicy, OrbitWeighted>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPassiveHealthCheckPolicy, ConnectFailurePolicy>());
        builder.Services.AddHostedService<OrbitDiscoveryWorker>();
        return builder;
    }
}
