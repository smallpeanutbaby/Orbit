using Orbit.Application.Operations;
using Orbit.Application.Outage;

namespace Orbit.Hosting;

/// <summary>定期核对内存副本，并在数据库中断和恢复时各记录一次日志。</summary>
internal sealed class OutageWorker(OutageMirror mirror, RuntimeMetrics metrics, ILogger<OutageWorker> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    // 中断期间缩短间隔，数据库恢复后尽快改为读取当前值。
    private static readonly TimeSpan Probe = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failing = false;
        var omitted = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await mirror.RefreshAsync(stoppingToken);
                if (failing) log.LogInformation("数据库已恢复，配置读取改为访问数据库。");
                failing = false;
                metrics.Alert("outage", null);
                var missing = mirror.Count().Omitted;
                // 超出上限后每次发布都可能改变数量，翻倍时才再次提醒，避免刷满日志。
                if (missing > 0 && (omitted == 0 || missing >= omitted * 2L))
                {
                    log.LogWarning("有 {Count} 项配置超出 Orbit__OutageCacheMb，数据库中断时无法读取。", missing);
                    omitted = missing;
                }
                if (missing == 0) omitted = 0;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                metrics.Alert("outage", mirror.IsAvailable
                    ? "数据库暂不可用，配置读取使用内存副本" : "数据库暂不可用，没有可用的内存副本");
                if (!failing) log.LogWarning("无法核对内存副本，类型 {Error}。数据库不可用时将以副本响应配置读取。", ex.GetType().Name);
                failing = true;
            }
            catch (Exception) { return; }
            await Task.Delay(mirror.IsDown ? Probe : Interval, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
