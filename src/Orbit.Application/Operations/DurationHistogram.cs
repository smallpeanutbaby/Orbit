using System.Diagnostics;

namespace Orbit.Application.Operations;

/// <summary>记录低基数的累计毫秒桶。每次只增加命中的单桶，读取时再累加，避免并发快照出现倒序。</summary>
public sealed class DurationHistogram
{
    private static readonly int[] Bounds = [1, 5, 10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 30000];
    private readonly long[] _counts = new long[Bounds.Length + 1];
    private long _ticks;

    /// <summary>使用单调时钟测量，系统时钟调整不会产生负耗时。</summary>
    public void Record(long started)
    {
        var elapsed = Stopwatch.GetElapsedTime(started);
        var bucket = 0;
        while (bucket < Bounds.Length && elapsed.TotalMilliseconds > Bounds[bucket]) bucket++;
        Interlocked.Increment(ref _counts[bucket]);
        Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    /// <summary>以秒返回总耗时，便于 Prometheus 使用 rate 计算均值。</summary>
    public double Seconds => Interlocked.Read(ref _ticks) / (double)TimeSpan.TicksPerSecond;

    /// <summary>最后一个桶的上界为空，代表正无穷。</summary>
    public IEnumerable<(double? UpperSeconds, long Count)> Read()
    {
        long count = 0;
        for (var i = 0; i < _counts.Length; i++)
        {
            count += Interlocked.Read(ref _counts[i]);
            yield return (i == Bounds.Length ? null : Bounds[i] / 1000d, count);
        }
    }
}
