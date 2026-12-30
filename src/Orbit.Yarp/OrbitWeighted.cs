using System.Globalization;
using Microsoft.AspNetCore.Http;
using Orbit.Client.Services;
using Yarp.ReverseProxy.LoadBalancing;
using Yarp.ReverseProxy.Model;

namespace Orbit.Yarp;

/// <summary>按 Orbit 中的实例权重分配请求。没有权重的静态目标按 1 计算。</summary>
internal sealed class OrbitWeighted : ILoadBalancingPolicy
{
    internal const string MetadataKey = "orbit.weight";

    public string Name => OrbitYarpExtensions.WeightedPolicy;

    /// <summary>YARP 已排除健康检查未通过的目标，这里只在剩余目标中选择。</summary>
    public DestinationState? PickDestination(HttpContext context, ClusterState cluster,
        IReadOnlyList<DestinationState> availableDestinations) =>
        availableDestinations.Count == 0 ? null : WeightedRandom.Pick(availableDestinations, Weight);

    private static double Weight(DestinationState destination) =>
        destination.Model.Config.Metadata?.TryGetValue(MetadataKey, out var text) is true &&
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var weight) &&
        double.IsFinite(weight) && weight > 0 ? weight : 1;
}
