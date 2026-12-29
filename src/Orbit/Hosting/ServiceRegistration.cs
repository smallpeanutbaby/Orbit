using Orbit.Application.Clusters;
using Orbit.Application.Configuration;
using Orbit.Application.Namespaces;
using Orbit.Application.Naming;
using Orbit.Application.Operations;

namespace Orbit.Hosting;

/// <summary>将应用用例、存储和节点生命周期组装到同一个宿主。</summary>
internal static class ServiceRegistration
{
    /// <summary>共享无状态用例和节点会话，数据库连接及事务仍按单次用例创建。</summary>
    internal static void AddOrbit(this IServiceCollection services, ServerOptions settings, IOrbitStore store)
    {
        services.AddSingleton(settings);
        services.AddSingleton(settings.Server);
        services.AddSingleton(store);
        services.AddSingleton<Registry>();
        services.AddSingleton<ConfigurationCenter>();
        services.AddSingleton<ConsoleService>();
        services.AddSingleton<NamespaceService>();
        services.AddSingleton<ClusterManager>();

        // 健康路由读取的启动和心跳时间必须来自正在运行的同一个后台任务。
        services.AddSingleton<NodeWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<NodeWorker>());
        services.AddOrbitLogin(settings);
    }
}
