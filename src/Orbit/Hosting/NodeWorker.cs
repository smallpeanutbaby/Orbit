using System.Diagnostics;

namespace Orbit.Hosting;

internal sealed class NodeWorker(ClusterManager manager, Deployment server,
    ILogger<NodeWorker> log, IHostApplicationLifetime lifetime) : BackgroundService
{
    private long _lastRenewal;
    public bool Ready => _lastRenewal != 0 &&
        Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastRenewal)).TotalMilliseconds < server.NodeTimeoutMs;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await manager.Join(cancellationToken);
        Interlocked.Exchange(ref _lastRenewal, Stopwatch.GetTimestamp());
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(server.NodeHeartbeatMs));
        var count = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (!await manager.Renew(++count % 3 == 0, stoppingToken))
                {
                    log.LogError("节点租约已被替换，当前进程停止服务。");
                    lifetime.StopApplication();
                    return;
                }
                Interlocked.Exchange(ref _lastRenewal, Stopwatch.GetTimestamp());
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("节点续约失败，将在下一轮重试。类型 {Error}", ex.GetType().Name);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try { await manager.Leave(cancellationToken); }
        catch (Exception) { log.LogWarning("数据库暂不可用，节点状态将按租约过期。"); }
    }
}
