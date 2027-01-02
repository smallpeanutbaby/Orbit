using System.Diagnostics;
using Orbit.Application.Clusters;
using Orbit.Application.Operations;
using Orbit.Application.Outage;
using Orbit.Application.Streaming;

namespace Orbit.Hosting;

/// <summary>维护本进程的节点租约，在正常关机时主动离开集群。</summary>
internal sealed class NodeWorker(ClusterManager manager, Deployment server,
    ILogger<NodeWorker> log, IHostApplicationLifetime lifetime, RuntimeMetrics metrics, OpenStreams streams, RegistryOutage outage,
    RuntimeApplier runtime) : BackgroundService
{
    private long _lastRenewal;

    /// <summary>只反映最近一次成功加入或续约的时效，不在每次健康检查中连接数据库。</summary>
    public bool Ready => _lastRenewal != 0 &&
        Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastRenewal)).TotalMilliseconds < server.NodeTimeoutMs;

    /// <summary>开始受理请求前完成入群。崩溃后马上重启时等待旧记录到期，与运行中的节点重名则阻止启动。</summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await manager.Join(timeout => log.LogWarning(
            "节点 {NodeId} 的记录尚未到期，可能是上次运行没有正常退出，最多等待 {Seconds} 秒后接管。", server.NodeId, timeout.TotalSeconds), cancellationToken);
        outage.Join(manager.SessionId);
        runtime.Apply(await manager.Runtime(cancellationToken));
        Interlocked.Exchange(ref _lastRenewal, Stopwatch.GetTimestamp());
        await base.StartAsync(cancellationToken);
    }

    /// <summary>定时更新节点状态，每三轮清理一次过期数据。短时数据库故障交给下一轮重试。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(server.NodeHeartbeatMs));
        var count = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                // 会话已被替换时必须结束旧进程，不能靠后续重试夺回同名节点。
                if (await manager.Renew(++count % 3 == 0, streams.Count, runtime.Revision, stoppingToken) is not { } order)
                {
                    log.LogError("节点租约已被替换，当前进程停止服务。");
                    lifetime.StopApplication();
                    return;
                }
                if (order.Draining != streams.IsDraining && !lifetime.ApplicationStopping.IsCancellationRequested)
                    log.LogInformation("{Action}，当前有 {Count} 条长连接。", order.Draining ? "开始迁出连接" : "恢复接收连接", streams.Count);
                streams.Follow(order);
                runtime.Apply(order.Runtime);
                metrics.Alert("renewal", null);
                outage.Written();
                Interlocked.Exchange(ref _lastRenewal, Stopwatch.GetTimestamp());
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                metrics.Count("renewal_failures");
                metrics.Alert("renewal", "节点续约失败，请检查数据库连接");
                log.LogWarning("节点续约失败，将在下一轮重试。类型 {Error}", ex.GetType().Name);
            }
        }
    }

    /// <summary>先停止后台续约，再释放本次会话，避免停止过程中重新上线。</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try { await manager.Leave(cancellationToken); }
        catch (Exception) { log.LogWarning("数据库暂不可用，节点状态将按租约过期。"); }
    }
}
