using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orbit.Client;

namespace Orbit.Ocelot;

/// <summary>每个允许的服务维持一条独立的 SSE 订阅，所有匹配的路由共享该服务的最新快照。</summary>
internal sealed class OrbitDiscoveryWorker(OrbitClient client, Dictionary<string, OrbitDiscoveryProvider> providers,
    ILogger<OrbitDiscoveryWorker> logger) : BackgroundService
{
    /// <summary>订阅与宿主共用停止令牌。一个服务失联不阻塞其他服务的更新。</summary>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(providers.Values.Select(provider => SubscribeAsync(provider, stoppingToken)));

    private async Task SubscribeAsync(OrbitDiscoveryProvider provider, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var update in provider.Target.StreamAsync(client, ct).ConfigureAwait(false))
                    provider.Publish(update.Value);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                // 只记录错误类型，令牌、响应正文及下游元数据不进入日志。
                logger.LogWarning("服务 {Service} 订阅中断，清空端点后重试。错误类型 {ErrorType}",
                    provider.Target.Service, error.GetType().Name);
            }
            finally
            {
                provider.Publish([]);
            }

            // SDK 已处理一般断网重连。授权撤销、无效响应等终止订阅后也允许自动恢复。
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
    }
}
