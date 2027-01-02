using Orbit.Application.Dns;
using Orbit.Dns;
using Orbit.Application.Clusters;
using Orbit.Application.Configuration;
using Orbit.Application.Namespaces;
using Orbit.Application.Naming;
using Orbit.Application.Operations;
using Orbit.Application.Outage;

namespace Orbit.Hosting;

/// <summary>将应用用例、存储和节点生命周期组装到同一个宿主。</summary>
internal static class ServiceRegistration
{
    /// <summary>共享无状态用例和节点会话，数据库连接及事务仍按单次用例创建。</summary>
    internal static void AddOrbit(this IServiceCollection services, ServerOptions settings,
        Orbit.Infrastructure.Database.OrbitStore store, IConfigurationSection section)
    {
        services.AddSingleton(settings);
        services.AddSingleton(settings.Server);
        services.AddSingleton<IOrbitStore>(store);
        services.AddSingleton(store.Streams);
        services.AddSingleton(new Orbit.Application.Operations.TrafficControl(settings.Limits));
        services.AddHostedService<TrafficWorker>();
        services.AddSingleton(settings.Cache);
        services.AddSingleton<Orbit.Application.Caching.ReadCache>();
        if (settings.Cache.Enabled) services.AddHostedService<CacheWorker>();
        services.AddSingleton<Orbit.Application.Streaming.IStreamStore>(
            new Orbit.Infrastructure.Streaming.StreamStore(settings.Database));
        services.AddSingleton<Orbit.Application.Streaming.Subscriptions>();
        services.AddSingleton<Orbit.Application.Streaming.RevisionCheck>();
        services.AddSingleton<Orbit.Application.Streaming.OpenStreams>();
        services.AddHostedService<DrainWorker>();
        // 迁移连接的时间不占用各个后台任务停止的时间。
        services.Configure<HostOptions>(host => host.ShutdownTimeout += settings.DrainTime);
        services.AddSingleton<Orbit.Application.Streaming.ChangeFeed>();
        services.AddSingleton<Orbit.Application.Streaming.ConnectionChecks>();
        services.AddSingleton<Orbit.Application.Streaming.AccountVersions>();
        services.AddSingleton<Orbit.Application.Applications.ApplicationCatalog>();
        services.AddSingleton<ConfigManagement>();
        services.AddSingleton<Registry>();
        services.AddSingleton(new DisconnectPolicy(settings.DisconnectGrace));
        services.AddSingleton<InstanceConnections>();
        services.AddSingleton<Orbit.Http.Streaming.LostInstances>();
        services.AddSingleton<ReleaseService>();
        var approval = settings.Server.RequireApproval;
        if (approval && !settings.Access.Enabled)
            throw new InvalidOperationException("审批必须先启用身份认证，以区分申请人与审批人。");
        services.AddSingleton(new ReleasePolicy(approval));
        var probes = section.GetSection("HealthChecks").GetChildren().Select(ProbeTarget.Read).ToArray();
        if (probes.Length > 256 || probes.Select(t => t.Key).Distinct().Count() != probes.Length)
            throw new InvalidOperationException("每节点最多配置 256 个探活目标，实例键不可重复。");
        services.AddSingleton(probes);
        services.AddSingleton<ProbeWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<ProbeWorker>());
        services.AddSingleton<ConfigurationCenter>();
        services.AddSingleton(settings.Outage);
        services.AddSingleton<OutageMirror>();
        if (settings.Outage.Enabled) services.AddHostedService<OutageWorker>();
        services.AddSingleton<IPeerLink, PeerClient>();
        services.AddSingleton<RegistryOutage>();
        services.AddSingleton<RegistryStore>();
        services.AddSingleton<Orbit.Application.Streaming.StreamOutage>();
        if (settings.Outage is { Enabled: true, Services: true }) services.AddHostedService<RegistryWorker>();
        services.AddSingleton<ConsoleService>();
        services.AddSingleton<NamespaceService>();
        services.AddSingleton<ClusterManager>();
        services.AddSingleton<Orbit.Application.Runtime.RuntimeControl>();
        services.AddSingleton<RuntimeApplier>();

        // 健康路由读取的启动和心跳时间必须来自正在运行的同一个后台任务。
        services.AddSingleton<NodeWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<NodeWorker>());
        // 取得节点身份之后才开始答复，停止时先于节点退出集群结束。
        if (settings.DnsEndpoints.Length > 0)
        {
            services.AddSingleton(provider => new DnsResolver(provider.GetRequiredService<Registry>(), settings.Dns, settings.Server.ClusterId));
            services.AddHostedService<DnsWorker>();
        }
        services.AddOrbitLogin(settings);
    }
}
