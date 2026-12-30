using Microsoft.AspNetCore.Http;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.Model;

namespace Orbit.Yarp;

/// <summary>Orbit 集群默认的被动健康检查。实例无法连接时立即避开，不等注册中心摘除。</summary>
/// <remarks>故障在换实例重试时标记，见 <see cref="FailoverForwarder"/>。业务返回的错误状态码不影响实例状态。</remarks>
internal sealed class ConnectFailurePolicy : IPassiveHealthCheckPolicy
{
    private const string PolicyName = "OrbitConnectFailure";
    internal static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(10);

    public string Name => PolicyName;

    public void RequestProxied(HttpContext context, ClusterState cluster, DestinationState destination) { }

    /// <summary>补充缺省的被动健康检查。调用方已经设置时原样保留，包括明确关闭的情况。</summary>
    internal static ClusterConfig AddTo(ClusterConfig cluster)
    {
        var health = cluster.HealthCheck ?? new();
        if (health.Passive is not null) return cluster;
        return cluster with
        {
            HealthCheck = health with
            {
                Passive = new() { Enabled = true, Policy = PolicyName, ReactivationPeriod = Cooldown },
                // 全部实例都刚发生故障时仍要尝试。启用了主动探测时，由调用方决定是否转发给不健康的实例。
                AvailableDestinationsPolicy = health.AvailableDestinationsPolicy ?? (health.Active?.Enabled == true
                    ? null : HealthCheckConstants.AvailableDestinations.HealthyOrPanic)
            }
        };
    }
}
