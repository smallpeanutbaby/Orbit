using Orbit.Application.Clusters;
using Orbit.Application.Runtime;
using Orbit.Application.Streaming;

namespace Orbit.UnitTests.Application.Streaming;

/// <summary>验证连接分批迁出，以及迁出期间的计数和接收状态。</summary>
public sealed class OpenStreamsTests
{
    private static readonly RuntimeOrder Unset = new(RuntimeSettings.Empty, 0);
    private static readonly NodeOrder Idle = new(false, 0, Unset), Drain = new(true, 0, Unset);
    private readonly OpenStreams _streams = new();

    private OpenStreams.Ticket[] Open(int count) => [.. Enumerable.Range(0, count).Select(_ => _streams.Enter()!)];

    private static int Leaving(IEnumerable<OpenStreams.Ticket> tickets) => tickets.Count(ticket => ticket.Leaving.IsCancellationRequested);

    private static async Task Until(Func<bool> check)
    {
        for (var i = 0; !check(); i++)
        {
            Assert.True(i < 500, "等待超时");
            await Task.Delay(10);
        }
    }

    /// <summary>全部连接分批收到通知，不会同时重连。迁出期间拒绝新的连接，取消后恢复。</summary>
    [Fact]
    public async Task DrainsInBatchesAndRefusesNewStreams()
    {
        var tickets = Open(120);
        _streams.Follow(Drain);
        Assert.True(_streams.IsDraining);
        Assert.Null(_streams.Enter());
        await Until(() => Leaving(tickets) >= 50);
        Assert.InRange(Leaving(tickets), 50, 100);
        // 连接真正断开之前仍计入数量，管理员据此判断能否停止节点。
        Assert.Equal(120, _streams.Count);
        await Until(() => Leaving(tickets) == 120);
        foreach (var ticket in tickets) ticket.Dispose();
        Assert.Equal(0, _streams.Count);

        _streams.Follow(Idle);
        using var back = _streams.Enter();
        Assert.NotNull(back);
        _streams.Follow(Idle);
        await Task.Delay(150);
        Assert.False(back.Leaving.IsCancellationRequested);
    }

    /// <summary>取消迁出后，还没有收到通知的连接留在本节点。</summary>
    [Fact]
    public async Task CancellingKeepsTheRemainingStreams()
    {
        var tickets = Open(200);
        _streams.Follow(Drain);
        await Until(() => Leaving(tickets) >= 50);
        _streams.Follow(Idle);
        await Task.Delay(250);
        var moved = Leaving(tickets);
        Assert.InRange(moved, 50, 150);
        await Task.Delay(150);
        Assert.Equal(moved, Leaving(tickets));
    }

    /// <summary>平衡时只迁出要求的数量，继续接收新的连接。已经安排的部分不再计入上报的数量。</summary>
    [Fact]
    public async Task BalancingMovesOnlyTheSurplus()
    {
        var tickets = Open(100);
        _streams.Follow(new(false, 70, Unset));
        Assert.Equal(30, _streams.Count);
        Assert.False(_streams.IsDraining);
        using var another = _streams.Enter();
        Assert.NotNull(another);
        await Until(() => Leaving(tickets) + (another.Leaving.IsCancellationRequested ? 1 : 0) == 70);
        await Task.Delay(150);
        Assert.Equal(70, Leaving(tickets) + (another.Leaving.IsCancellationRequested ? 1 : 0));
        Assert.Equal(31, _streams.Count);
    }

    /// <summary>停止前在限定时间内迁完，并等满时长让负载均衡发现。续约取得的要求不再生效。</summary>
    [Fact]
    public async Task ShutdownMovesEverythingWithinTheLimit()
    {
        var tickets = Open(900);
        var draining = _streams.DrainAsync(TimeSpan.FromMilliseconds(1000), default);
        _streams.Follow(Idle);
        Assert.Null(_streams.Enter());
        await Until(() => Leaving(tickets) == 900);
        Assert.False(draining.IsCompleted);
        await draining;
        Assert.False(_streams.Stopped.IsCancellationRequested);
        _streams.Stop();
        Assert.True(_streams.Stopped.IsCancellationRequested);
    }
}
