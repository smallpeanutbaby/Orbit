using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orbit.Client;
using Orbit.Client.Services;
using Yarp.ReverseProxy.Configuration;

namespace Orbit.Yarp;

/// <summary>每个集群订阅一次，按完整快照替换目标。普通转发请求无需读取注册中心。</summary>
internal sealed class OrbitDiscoveryWorker(OrbitClient client, IEnumerable<IProxyConfigProvider> sources,
    ILogger<OrbitDiscoveryWorker> logger) : BackgroundService
{
    /// <summary>按宿主生命周期并行运行订阅，让不同集群独立处理更新和断线。</summary>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(sources.OfType<OrbitClusterSource>().Select(source =>
            source.Target.TrackAsync(client, source.Publish, error => Report(source, error), ct: stoppingToken)));

    // 注册中心故障不应中断业务流量，只有撤销读取权限才清空目标。只记录错误类型，不输出响应正文。
    private void Report(OrbitClusterSource source, Exception error)
    {
        if (error is EmptyListException)
            logger.LogWarning("Orbit 集群 {ClusterId} 的实例列表突然变空，推空保护继续使用最后的 {Count} 个目标",
                source.ClusterId, source.GetConfig().Clusters[0].Destinations!.Count);
        else logger.LogWarning("Orbit 集群 {ClusterId} 订阅中断，正在重试，当前保留 {Count} 个目标。错误类型 {Error}",
            source.ClusterId, source.GetConfig().Clusters[0].Destinations!.Count, error.GetType().Name);
    }
}
