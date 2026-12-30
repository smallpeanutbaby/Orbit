using Microsoft.AspNetCore.Http;
using Ocelot.LoadBalancer.Errors;
using Ocelot.LoadBalancer.Interfaces;
using Ocelot.Responses;
using Ocelot.ServiceDiscovery.Providers;
using Ocelot.Values;

namespace Orbit.Ocelot;

/// <summary>按 Orbit 中的实例权重分配请求。类型名就是 LoadBalancerOptions.Type 的取值。</summary>
internal sealed class OrbitWeighted(IServiceDiscoveryProvider provider) : ILoadBalancer
{
    public string Type => nameof(OrbitWeighted);

    /// <summary>没有可用实例时与内置策略返回相同的错误，网关给出一致的状态码。</summary>
    public Task<Response<ServiceHostAndPort>> LeaseAsync(HttpContext httpContext) =>
        Task.FromResult<Response<ServiceHostAndPort>>((provider as OrbitDiscoveryProvider)?.Pick() is { } address
            ? new OkResponse<ServiceHostAndPort>(new(address.Address.ToString(), address.Port))
            : new ErrorResponse<ServiceHostAndPort>(new ServicesAreEmptyError("Orbit 没有可用实例。")));

    /// <summary>选择时不记录连接数，无需归还。</summary>
    public void Release(ServiceHostAndPort hostAndPort) { }
}
