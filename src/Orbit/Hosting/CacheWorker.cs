using Orbit.Application.Caching;

namespace Orbit.Hosting;

/// <summary>定期与数据库核对内存中的内容。没有可以使用内存的读取时不访问数据库。</summary>
internal sealed class CacheWorker(ReadCache cache) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(400);
    // 依次读取多个新的命名空间时合并核对。
    private static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(50);
    // 连接没有响应时不一直等待。超过时限后读取已经改为访问数据库。
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var pause = Spacing;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                limit.CancelAfter(Limit);
                await cache.CheckAsync(limit.Token);
            }
            // 节点续约会报告数据库故障，这里只需隔一段时间再试。
            catch (Exception) { pause = Interval; }
            await Task.Delay(pause, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await cache.WaitAsync(Interval - Spacing, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
