using System.Diagnostics;
using Orbit.Application.Operations;
using Orbit.Domain.Streaming;

namespace Orbit.UnitTests.Application.Operations;

/// <summary>检查推送统计的口径。</summary>
public sealed class PushMetricsTests
{
    [Fact]
    public void OnlyChangesCountTowardsLatency()
    {
        var push = new PushMetrics();
        push.Record(100, null);
        push.Record(20, Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency);
        push.Fail();
        Assert.Equal((2, 1, 120), (push.Sent, push.Failed, push.Bytes));
        Assert.Equal(1, push.Latency.Read().Last().Count);
        // 2 秒落在 1 到 2.5 秒的区间。
        Assert.Equal([(1d, 0L), (2.5, 1L)], push.Latency.Read().Where(b => b.UpperSeconds is 1 or 2.5)
            .Select(b => (b.UpperSeconds!.Value, b.Count)));
        Assert.InRange(push.Latency.Seconds, 2, 3);
    }

    [Fact]
    public void KindsAreCountedSeparately()
    {
        var metrics = new RuntimeMetrics();
        metrics.Push(StreamTarget.ConfigKind).Open();
        metrics.Push(StreamTarget.ServiceKind).Fail();
        Assert.Equal((1, 0), (metrics.ConfigPush.Connections, metrics.ServicePush.Connections));
        Assert.Equal((0, 1), (metrics.ConfigPush.Failed, metrics.ServicePush.Failed));
    }
}
