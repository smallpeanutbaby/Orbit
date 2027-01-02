using Orbit.Application.Operations;
using Orbit.Domain.Common;

namespace Orbit.UnitTests.Application.Operations;

/// <summary>验证各类上限互不影响，只统计时不拒绝，以及调整上限后立即生效。</summary>
public sealed class TrafficControlTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();

    private static int Accepted(TrafficControl traffic, TrafficKind kind, string source, int times) =>
        Enumerable.Range(0, times).Count(_ => traffic.Enter(kind, source) is null);

    /// <summary>每类请求各有一秒的额度，用完后按速率恢复，被拒绝时给出等待时间。</summary>
    [Fact]
    public void LimitsEachKindSeparately()
    {
        var traffic = new TrafficControl(new() { Mode = TrafficMode.Enforce, ReadsPerSecond = 10, RegistrationsPerSecond = 2 }, _clock);
        Assert.Equal(10, Accepted(traffic, TrafficKind.Reads, "a", 15));
        Assert.Equal(2, Accepted(traffic, TrafficKind.Registrations, "a", 3));
        Assert.Equal(1000, Accepted(traffic, TrafficKind.Management, "a", 1000));
        Assert.Equal(0.5, traffic.Enter(TrafficKind.Registrations, "a")!.Value.TotalSeconds, 3);
        _clock.Now += TimeSpan.FromMilliseconds(500);
        Assert.Equal(5, Accepted(traffic, TrafficKind.Reads, "b", 15));
        // 长时间空闲也只累积一秒的额度，系统时间回拨不增加额度。
        _clock.Now += TimeSpan.FromHours(1);
        Assert.Equal(10, Accepted(traffic, TrafficKind.Reads, "a", 15));
        _clock.Now -= TimeSpan.FromMinutes(1);
        Assert.Equal(0, Accepted(traffic, TrafficKind.Reads, "a", 5));
        Assert.Equal((0, 25), traffic.Total(TrafficKind.Reads));
    }

    /// <summary>单个来源超出的请求不占用所有应用共用的额度。</summary>
    [Fact]
    public void KeepsOneSourceFromUsingTheSharedAllowance()
    {
        var traffic = new TrafficControl(new() { Mode = TrafficMode.Enforce, ReadsPerSecond = 10, RequestsPerIpPerSecond = 4 }, _clock);
        Assert.Equal(4, Accepted(traffic, TrafficKind.Reads, "noisy", 100));
        Assert.Equal(4, Accepted(traffic, TrafficKind.Reads, "quiet", 4));
        Assert.Equal((97 - 1, TrafficKind.IpRequests, "noisy"), traffic.TakeRecent());
        Assert.Null(traffic.TakeRecent());
    }

    /// <summary>只统计时全部放行，改为拒绝或关闭后立即生效。</summary>
    [Fact]
    public void AppliesANewModeImmediately()
    {
        var limits = new TrafficLimits { Mode = TrafficMode.Observe, ManagementPerSecond = 1, Connections = 2, ConnectionsPerIp = 1 };
        var traffic = new TrafficControl(limits, _clock);
        Assert.Equal(5, Accepted(traffic, TrafficKind.Management, "a", 5));
        Assert.Equal((4, 0), traffic.Total(TrafficKind.Management));
        Assert.True(traffic.Connect("a"));
        Assert.True(traffic.Connect("a"));
        Assert.Equal((1, 0), traffic.Total(TrafficKind.IpConnections));

        // 已经建立的连接保留，新连接按上限拒绝。
        traffic.Limits = limits with { Mode = TrafficMode.Enforce };
        Assert.Equal(0, Accepted(traffic, TrafficKind.Management, "a", 5));
        Assert.False(traffic.Connect("b"));
        Assert.Equal((0, 1), traffic.Total(TrafficKind.Connections));
        traffic.Disconnect("a");
        Assert.True(traffic.Connect("b"));
        Assert.Equal(2, traffic.Open);

        traffic.Limits = new();
        Assert.Equal(5, Accepted(traffic, TrafficKind.Management, "a", 5));
        Assert.True(traffic.Connect("b"));
        Assert.Throws<Fault>(() => traffic.Limits = new() { ReadsPerSecond = -1 });
    }
}
