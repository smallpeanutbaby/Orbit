using System.Net;
using Ocelot.ServiceDiscovery.Providers;
using Ocelot.Values;
using Orbit.Client.Services;

namespace Orbit.Ocelot;

/// <summary>Ocelot 在请求路径仅读取当前完整快照，地址变动由单独的后台订阅提供。</summary>
internal sealed class OrbitDiscoveryProvider(OrbitServiceTarget target) : IServiceDiscoveryProvider
{
    private readonly EndpointCooldown _cooldown = new(TimeSpan.FromSeconds(10));
    private (Service Service, ServiceEndpoint Endpoint)[] _services = [];

    internal OrbitServiceTarget Target { get; } = target;
    internal int Count => Volatile.Read(ref _services).Length;
    internal static IServiceDiscoveryProvider Empty { get; } = new NoDestinations();

    // 更换整批服务，避免转发线程看到同一快照的不完整状态。协议和路径只由网关路由指定。
    internal void Publish(IReadOnlyList<ServiceEndpoint> endpoints)
    {
        var services = endpoints.Select(endpoint => (new Service(Target.Service,
            new ServiceHostAndPort(endpoint.Address.Address.ToString(), endpoint.Address.Port),
            endpoint.Address.ToString(), string.Empty, []), endpoint));
        Volatile.Write(ref _services, services.ToArray());
        _cooldown.Retain(endpoints.Select(endpoint => endpoint.Address));
    }

    /// <summary>实例无法连接，10 秒内优先选择其他实例，对所有负载均衡策略生效。</summary>
    internal void ReportFailure(IPEndPoint address) => _cooldown.Report(address);

    // 按权重选择一个地址，没有可用实例时返回 null。
    internal IPEndPoint? Pick(IReadOnlyList<IPEndPoint>? tried = null)
    {
        var services = Current();
        if (tried is not null) services = services.Where(item => !tried.Contains(item.Endpoint.Address)).ToArray();
        return services.Count == 0 ? null : WeightedRandom.Pick(services, static item => item.Endpoint.Weight).Endpoint.Address;
    }

    private IReadOnlyList<(Service Service, ServiceEndpoint Endpoint)> Current() =>
        _cooldown.Prefer(Volatile.Read(ref _services), static item => item.Endpoint.Address);

    /// <summary>每次返回独立列表，负载均衡器修改列表不会影响其他请求。</summary>
    public Task<List<Service>> GetAsync() => Task.FromResult(Current().Select(item => item.Service).ToList());

    private sealed class NoDestinations : IServiceDiscoveryProvider
    {
        public Task<List<Service>> GetAsync() => Task.FromResult(new List<Service>());
    }
}
