using Orbit.Application.Operations;
using Orbit.Infrastructure.Recovery;

namespace Orbit.Hosting;

/// <summary>一个集群只在指定的发布节点启用。每轮导出完成后才等下一周期，慢磁盘不会堆积任务。</summary>
internal sealed class BackupWorker(RecoveryOptions plan, ServerOptions settings, NodeWorker node,
    RuntimeMetrics metrics, ILogger<BackupWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var writer = new SnapshotWriter(settings.Database, settings.Server.ClusterId);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!node.Ready) throw new InvalidOperationException("节点未就绪。");
                var stamp = await writer.Export(plan.Path, plan.Key, stoppingToken);
                metrics.Count("backup_success");
                metrics.Alert("backup", null);
                log.LogDebug("快照已发布 {Snapshot}", stamp);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                metrics.Count("backup_failure");
                metrics.Alert("backup", "备份失败，保留上次完整快照");
                log.LogWarning("快照发布失败 {Error}", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(plan.Interval), stoppingToken);
        }
    }
}
