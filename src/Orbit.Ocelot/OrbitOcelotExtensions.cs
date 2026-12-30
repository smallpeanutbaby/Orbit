using Microsoft.Extensions.DependencyInjection;
using Ocelot.Configuration;
using Ocelot.DependencyInjection;
using Ocelot.Requester;
using Ocelot.ServiceDiscovery;
using Orbit.Client;
using Orbit.Client.Services;

namespace Orbit.Ocelot;

/// <summary>为 Ocelot 的显式服务路由提供 Orbit 服务发现。</summary>
public static class OrbitOcelotExtensions
{
    /// <summary>注册允许的目标。应用须提供单例 <see cref="OrbitClient"/>，并将全局发现类型设为 OrbitDiscoveryProvider。</summary>
    /// <param name="builder">由 AddOcelot 返回的网关构建器。</param>
    /// <param name="targets">每个 ServiceName 只绑定一个确定的命名空间、分组与可用区范围。</param>
    /// <returns>原构建器，便于继续注册 Ocelot 的其他功能。</returns>
    public static IOcelotBuilder AddOrbitDiscovery(this IOcelotBuilder builder, params OrbitServiceTarget[] targets)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Length == 0) throw new ArgumentException("请至少指定一个 Orbit 目标。", nameof(targets));
        if (builder.Services.Any(d => d.ServiceType == typeof(ServiceDiscoveryFinderDelegate)))
            throw new InvalidOperationException("Ocelot 已配置服务发现，请一次注册所有 Orbit 目标。");

        // Ocelot 的发现配置在网关内全局生效。复制清单并在构建前拒绝可能串用环境的同名项。
        var allowed = new Dictionary<string, OrbitServiceTarget>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (!allowed.TryAdd(target.Service, target))
                throw new ArgumentException($"重复的 Orbit 服务名 {target.Service}。", nameof(targets));
        }

        builder.Services.AddSingleton(_ => allowed.Values.ToDictionary(
            target => target.Service, target => new OrbitDiscoveryProvider(target), StringComparer.Ordinal));
        builder.Services.AddHostedService<OrbitDiscoveryWorker>();
        // 未声明的服务或不匹配的命名空间一律没有后端，不能从请求内容追加订阅。
        builder.Services.AddSingleton<ServiceDiscoveryFinderDelegate>((services, config, route) =>
            string.Equals(config.Type, nameof(OrbitDiscoveryProvider), StringComparison.OrdinalIgnoreCase)
                ? Find(services, route) ?? OrbitDiscoveryProvider.Empty : OrbitDiscoveryProvider.Empty);
        // 包装已注册的处理器工厂，应用自己的处理器和熔断设置照常工作。
        var inner = builder.Services.Last(entry => entry.ServiceType == typeof(IDelegatingHandlerFactory));
        builder.Services.AddSingleton<IDelegatingHandlerFactory>(services => new FailoverHandlerFactory(
            (IDelegatingHandlerFactory)(inner.ImplementationInstance ?? inner.ImplementationFactory?.Invoke(services) ??
                ActivatorUtilities.CreateInstance(services, inner.ImplementationType!)), route => Find(services, route)));
        // 路由把 LoadBalancerOptions.Type 设为 OrbitWeighted 时启用，其他策略不受影响。
        return builder.AddCustomLoadBalancer((_, provider) => new OrbitWeighted(provider));
    }

    private static OrbitDiscoveryProvider? Find(IServiceProvider services, DownstreamRoute route) =>
        !string.IsNullOrEmpty(route.ServiceName) && services.GetRequiredService<Dictionary<string, OrbitDiscoveryProvider>>()
            .TryGetValue(route.ServiceName, out var provider) &&
        (string.IsNullOrEmpty(route.ServiceNamespace) || provider.Target.NamespaceId == route.ServiceNamespace) ? provider : null;
}
