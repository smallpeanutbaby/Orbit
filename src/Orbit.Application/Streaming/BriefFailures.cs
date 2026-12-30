using System.Diagnostics;

namespace Orbit.Application.Streaming;

/// <summary>重试由多条连接共用的查询。一次失败会断开其中所有连接，因此先容忍短暂故障。</summary>
internal static class BriefFailures
{
    // 与变更读取循环的容忍时间一致。
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>read 须能安全重复。持续失败时抛出，不返回之前的结果。</summary>
    internal static async Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> read)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try { return await read(limit.Token); }
            catch (Exception) when (Stopwatch.GetElapsedTime(started) < Tolerance)
            {
                await Task.Delay(RetryDelay, limit.Token);
            }
        }
    }
}
