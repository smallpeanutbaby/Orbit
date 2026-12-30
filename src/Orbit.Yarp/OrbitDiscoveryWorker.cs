using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orbit.Client;
using Yarp.ReverseProxy.Configuration;

namespace Orbit.Yarp;

/// <summary>每个集群订阅一次，按完整快照替换目标。普通转发请求无需读取注册中心。</summary>
internal sealed class OrbitDiscoveryWorker(OrbitClient client, IEnumerable<IProxyConfigProvider> sources,
    ILogger<OrbitDiscoveryWorker> logger) : BackgroundService
{
    /// <summary>按宿主生命周期并行运行订阅，让不同集群独立处理更新和断线。</summary>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(sources.OfType<OrbitClusterSource>().Select(source => WatchAsync(source, stoppingToken)));

    private async Task WatchAsync(OrbitClusterSource source, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // SDK 已处理瞬时断线和退避重连，失去连接时会先推送空列表。
                await foreach (var update in source.Target.StreamAsync(client, ct))
                    source.Publish(update.Value);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // 授权被撤销、节点身份不符或协议错误会终止订阅。只记录错误类型，不输出响应正文。
                logger.LogWarning("Orbit 集群 {ClusterId} 订阅中断，清空目标并稍后重试。错误类型 {Error}",
                    source.ClusterId, ex.GetType().Name);
            }
            finally
            {
                source.Publish([]);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }
}
