using System.Net;
using Ocelot.ServiceDiscovery.Providers;
using Ocelot.Values;
using Orbit.Client.Services;

namespace Orbit.Ocelot;

/// <summary>Ocelot 在请求路径仅读取当前完整快照，地址变动由单独的后台订阅提供。</summary>
internal sealed class OrbitDiscoveryProvider(OrbitServiceTarget target) : IServiceDiscoveryProvider
{
    private Service[] _services = [];

    internal OrbitServiceTarget Target { get; } = target;
    internal static IServiceDiscoveryProvider Empty { get; } = new NoDestinations();

    // 更换整批服务，避免转发线程看到同一快照的不完整状态。协议和路径只由网关路由指定。
    internal void Publish(IReadOnlyList<IPEndPoint> endpoints)
    {
        var services = endpoints.Select(endpoint => new Service(Target.Service,
            new ServiceHostAndPort(endpoint.Address.ToString(), endpoint.Port), endpoint.ToString(), string.Empty, []));
        Volatile.Write(ref _services, services.ToArray());
    }

    /// <summary>每次返回独立列表，负载均衡器修改列表不会影响其他请求。</summary>
    public Task<List<Service>> GetAsync() => Task.FromResult(new List<Service>(Volatile.Read(ref _services)));

    private sealed class NoDestinations : IServiceDiscoveryProvider
    {
        public Task<List<Service>> GetAsync() => Task.FromResult(new List<Service>());
    }
}
