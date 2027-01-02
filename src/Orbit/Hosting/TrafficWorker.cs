using Orbit.Application.Operations;

namespace Orbit.Hosting;

/// <summary>定期汇总超出流量上限的请求，写入一条日志和入口告警，避免逐个请求记录。</summary>
internal sealed class TrafficWorker(TrafficControl traffic, RuntimeMetrics metrics, ILogger<TrafficWorker> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>一个周期内没有超出时清除告警。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (traffic.TakeRecent() is not var (count, kind, source))
            {
                metrics.Alert("traffic", null);
                continue;
            }
            var enforced = traffic.Limits.Mode == TrafficMode.Enforce;
            log.LogWarning("过去 {Seconds} 秒有 {Count} 个请求超出流量上限，{Action}。最多的类别为 {Kind}，来源 {Source}",
                Interval.TotalSeconds, count, enforced ? "已拒绝" : "仅统计", kind, source);
            metrics.Alert("traffic", enforced ? "部分请求超出流量上限，已被拒绝" : null);
        }
    }
}
