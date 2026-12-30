using System.Net;
using Microsoft.AspNetCore.Http;
using Orbit.Client.Services;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.LoadBalancing;
using Yarp.ReverseProxy.Model;
using Yarp.ReverseProxy.SessionAffinity;

namespace Orbit.Yarp;

/// <summary>转发到 Orbit 集群时，实例无法连接就换一个实例，客户端不会收到 502。其他集群原样转发。</summary>
internal sealed class FailoverForwarder(IHttpForwarder inner, IEnumerable<IProxyConfigProvider> sources,
    IEnumerable<ILoadBalancingPolicy> policies, IDestinationHealthUpdater health) : IHttpForwarder
{
    private readonly HashSet<string> _clusters = sources.OfType<OrbitClusterSource>()
        .Select(source => source.ClusterId).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public ValueTask<ForwarderError> SendAsync(HttpContext context, string destinationPrefix, HttpMessageInvoker httpClient,
        ForwarderRequestConfig requestConfig, HttpTransformer transformer) =>
        SendAsync(context, destinationPrefix, httpClient, requestConfig, transformer, CancellationToken.None);

    public ValueTask<ForwarderError> SendAsync(HttpContext context, string destinationPrefix, HttpMessageInvoker httpClient,
        ForwarderRequestConfig requestConfig, HttpTransformer transformer, CancellationToken cancellationToken)
    {
        // 应用直接调用 IHttpForwarder 时没有代理上下文。
        var proxy = context.Features.Get<IReverseProxyFeature>();
        if (proxy is not null && _clusters.Contains(proxy.Cluster.Config.ClusterId))
            httpClient = new Invoker(this, context, proxy, httpClient);
        return inner.SendAsync(context, destinationPrefix, httpClient, requestConfig, transformer, cancellationToken);
    }

    // 会话只能留在原实例时，不能换到其他实例。
    private static bool CanMove(SessionAffinityConfig? affinity) => affinity?.Enabled != true ||
        (affinity.FailurePolicy ?? SessionAffinityConstants.FailurePolicies.Redistribute)
        .Equals(SessionAffinityConstants.FailurePolicies.Redistribute, StringComparison.OrdinalIgnoreCase);

    // 目标 ID 就是实例地址。网关的转换规则把请求改到其他地址时，不能算作实例故障，也不换实例。
    private static bool IsCurrent(IReverseProxyFeature proxy, IPEndPoint address) =>
        proxy.ProxiedDestination?.DestinationId == address.ToString();

    private void Avoid(IReverseProxyFeature proxy, IPEndPoint address)
    {
        if (!IsCurrent(proxy, address) || proxy.Cluster.Config.HealthCheck?.Passive is not { Enabled: true } passive) return;
        var (cluster, failed) = (proxy.Route.Cluster!, proxy.ProxiedDestination!);
        // 保留最后一个实例。网络短暂中断时全部摘除，会让恢复后的服务继续不可用。
        if (cluster.DestinationsState.AvailableDestinations.Any(item => item != failed && item.Health.Passive != DestinationHealth.Unhealthy))
            health.SetPassive(cluster, failed, DestinationHealth.Unhealthy, passive.ReactivationPeriod ?? ConnectFailurePolicy.Cooldown);
    }

    /// <summary>按集群的负载均衡策略，在本次请求还没有试过的实例中选择。</summary>
    private IPEndPoint? Next(HttpContext context, IReverseProxyFeature proxy, IReadOnlyList<IPEndPoint> tried)
    {
        if (!IsCurrent(proxy, tried[^1]) || !CanMove(proxy.Cluster.Config.SessionAffinity)) return null;
        var cluster = proxy.Route.Cluster!;
        var skip = tried.Select(address => address.ToString()).ToHashSet(StringComparer.Ordinal);
        var others = cluster.DestinationsState.AvailableDestinations.Where(item => !skip.Contains(item.DestinationId)).ToArray();
        // 其余实例都在冷却时也要尝试，其中可能有已经恢复的。主动探测判定为不健康的仍然排除。
        if (others.Length == 0)
            others = cluster.DestinationsState.AllDestinations.Where(item => !skip.Contains(item.DestinationId) &&
                item.Health.Active != DestinationHealth.Unhealthy).ToArray();
        if (others.Length == 0) return null;
        var name = proxy.Cluster.Config.LoadBalancingPolicy ?? LoadBalancingPolicies.PowerOfTwoChoices;
        var policy = policies.First(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (policy.PickDestination(context, cluster, others) is not { } other) return null;
        // 会话保持、日志和健康检查策略读取的是实际处理请求的实例。
        proxy.ProxiedDestination = other;
        return IPEndPoint.Parse(other.DestinationId);
    }

    private sealed class Invoker(FailoverForwarder owner, HttpContext context, IReverseProxyFeature proxy,
        HttpMessageInvoker client) : HttpMessageInvoker(Unused, disposeHandler: false)
    {
        // 基类要求提供处理器。请求始终交给 YARP 为集群创建的客户端，不会经过这里。
        private static readonly HttpMessageHandler Unused = new SocketsHttpHandler();

        public override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            ConnectFailover.SendAsync(request, client.SendAsync, address => owner.Avoid(proxy, address),
                tried => new(owner.Next(context, proxy, tried)), cancellationToken);
    }
}
