using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orbit.Client;
using Orbit.Client.Services;

namespace Orbit.Ocelot;

/// <summary>每个允许的服务维持一条独立的 SSE 订阅，所有匹配的路由共享该服务的最新快照。</summary>
internal sealed class OrbitDiscoveryWorker(OrbitClient client, Dictionary<string, OrbitDiscoveryProvider> providers,
    ILogger<OrbitDiscoveryWorker> logger) : BackgroundService
{
    /// <summary>订阅与宿主共用停止令牌。一个服务失联不阻塞其他服务的更新。</summary>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(providers.Values.Select(provider =>
            provider.Target.TrackAsync(client, provider.Publish, error => Report(provider, error), ct: stoppingToken)));

    // 注册中心故障不应中断业务流量，只有撤销读取权限才清空端点。令牌、响应正文及下游元数据不进入日志。
    private void Report(OrbitDiscoveryProvider provider, Exception error)
    {
        if (error is EmptyListException)
            logger.LogWarning("服务 {Service} 的实例列表突然变空，推空保护继续使用最后的 {Count} 个端点", provider.Target.Service, provider.Count);
        else logger.LogWarning("服务 {Service} 订阅中断，正在重试，当前保留 {Count} 个端点。错误类型 {ErrorType}",
            provider.Target.Service, provider.Count, error.GetType().Name);
    }
}
