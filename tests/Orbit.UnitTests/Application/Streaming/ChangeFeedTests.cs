using Orbit.Application.Abstractions;
using Orbit.Application.Configuration;
using Orbit.Application.Streaming;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;
using Orbit.Domain.Streaming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Streaming;

/// <summary>验证共享读取循环的数据库开销、变更发现、租约边界和故障处理。真实数据库的提交顺序由进程测试覆盖。</summary>
public sealed class ChangeFeedTests : IDisposable
{
    private const string Cluster = "alpha";
    private static readonly ServiceKey Orders = new("dev", "shop", "orders");
    private static readonly StreamTarget Target = StreamTarget.Service(Orders);
    private static readonly ConfigKey Flag = new("dev", "shop", "flag");
    private readonly FeedStore _store = new();
    private readonly StreamSignal _signals = new();
    private readonly ChangeFeed _feed;
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(20));

    public ChangeFeedTests() => _feed = new(_store, _signals);

    public void Dispose() => _limit.Dispose();

    /// <summary>空闲时每轮只有一次查询，不随目标和订阅者数量增长。最后一位离开后不再访问数据库。</summary>
    [Fact]
    public async Task IdleCostDoesNotGrowWithSubscribers()
    {
        var views = Enumerable.Range(0, 100).SelectMany(i => new[]
        {
            _feed.Observe(Cluster, StreamTarget.Service(Orders with { ServiceName = $"service-{i}" })),
            _feed.Observe(Cluster, StreamTarget.Config(Flag with { Name = $"key-{i}" }))
        }).ToArray();
        foreach (var view in views) await Next(view);

        var before = _store.Reads;
        await Task.Delay(1500, _limit.Token);
        Assert.InRange(_store.Reads - before, 1, 5);

        foreach (var view in views) view.Dispose();
        await Task.Delay(100, _limit.Token);
        before = _store.Reads;
        await Task.Delay(700, _limit.Token);
        Assert.Equal(before, _store.Reads);
    }

    /// <summary>其他节点的提交没有本机通知，仍能从审计位置发现。只推送给受影响的目标。</summary>
    [Fact]
    public async Task FindsCommitsFromOtherNodesAndNotifiesOnlyAffectedTargets()
    {
        using var orders = _feed.Observe(Cluster, Target);
        using var other = _feed.Observe(Cluster, StreamTarget.Service(Orders with { ServiceName = "billing" }));
        await Next(orders);
        await Next(other);
        Assert.Empty(orders[Target].Hosts);

        Commit(db => Save(db, Host(db.Now)));
        await Next(orders);
        Assert.Equal("10.0.0.1", Assert.Single(orders[Target].Hosts).Ip);
        Assert.False(await other.WaitAsync(TimeSpan.FromMilliseconds(600), _limit.Token));
    }

    /// <summary>失联、恢复和过期都不写审计，按租约时间发现。正常心跳不触发推送。</summary>
    [Fact]
    public async Task FollowsLeaseBoundariesWithoutCommits()
    {
        Commit(db => Save(db, Host(db.Now)));
        using var view = _feed.Observe(Cluster, Target);
        await Next(view);

        _store.Change(db => { db.Now += 16_000; Save(db, Host(db.Now)); });
        Assert.False(await view.WaitAsync(TimeSpan.FromMilliseconds(900), _limit.Token));

        _store.Change(db => db.Now += 15_000);
        await Next(view);
        Assert.False(Assert.Single(view[Target].Hosts).Healthy);

        _store.Change(db => Save(db, Host(db.Now)));
        await Next(view);
        Assert.True(Assert.Single(view[Target].Hosts).Healthy);

        _store.Change(db => db.Now += 30_000);
        await Next(view);
        Assert.Empty(view[Target].Hosts);
    }

    /// <summary>共享结果可能早于新请求。监听者已经持有较新修订号时，不能收到回退的旧版本。</summary>
    [Fact]
    public async Task ListenerNeverSeesStateReadBeforeItsRequest()
    {
        var center = new ConfigurationCenter(_store, _feed);
        var scope = new UserScope(Cluster, "reader");
        var target = StreamTarget.Config(Flag);
        Commit(db => Publish(db, 1));
        using var earlier = _feed.Observe(Cluster, target);
        await Next(earlier);

        // 不写审计，共享状态此时仍停留在修订号 1。
        _store.Change(db => Publish(db, 2));
        Assert.Empty(await center.Listen(scope, [new(Flag, 2)], 1, _limit.Token));
        await Next(earlier);
        Assert.Equal(2, earlier[target].Revision);

        var waiting = center.Listen(scope, [new(Flag, 2), new(Flag with { Name = "other" }, 0)], 15_000, _limit.Token);
        Commit(db => Publish(db, 3));
        _signals.Notify(Cluster, Flag.NamespaceId);
        Assert.Equal(new[] { new Watch(Flag, 3) }, await waiting);
    }

    /// <summary>直接修改数据库不留审计，由定期完整核对发现。</summary>
    [Fact]
    public async Task PeriodicallyRereadsEverything()
    {
        var target = StreamTarget.Config(Flag);
        using var view = _feed.Observe(Cluster, target);
        await Next(view);
        _store.Change(db => Publish(db, 5));
        Assert.False(await view.WaitAsync(TimeSpan.FromMilliseconds(600), _limit.Token));

        _store.Change(db => db.Now += 40_000);
        await Next(view);
        Assert.Equal(5, view[target].Revision);
    }

    /// <summary>短暂故障不影响现有订阅者。持续故障时让它们断开重连，之后的新订阅重新开始读取。</summary>
    [Fact]
    public async Task ToleratesBriefFailuresAndEndsOnLongOnes()
    {
        using var view = _feed.Observe(Cluster, Target);
        await Next(view);
        _store.Down = true;
        await Task.Delay(700, _limit.Token);
        _store.Down = false;
        Commit(db => Save(db, Host(db.Now)));
        await Next(view);
        Assert.Single(view[Target].Hosts);

        _store.Down = true;
        await Assert.ThrowsAsync<IOException>(() => view.WaitAsync(TimeSpan.FromSeconds(10), _limit.Token));
        _store.Down = false;
        using var later = _feed.Observe(Cluster, Target);
        await Next(later);
        Assert.Single(later[Target].Hosts);
    }

    private async Task Next(StreamView view) => Assert.True(await view.WaitAsync(TimeSpan.FromSeconds(5), _limit.Token));

    // 模拟带审计的业务提交，但不通知本机。
    private void Commit(Action<TestStore> change) => _store.Change(db =>
    {
        change(db);
        db.Audit("dev", "test.change", "target", "writer");
    });

    private static void Save(TestStore db, Instance host) => db.Instances[host.Identity()] = host;

    private static Instance Host(long beat) => new(Orders.NamespaceId, Orders.GroupName, Orders.ServiceName, "east",
        "10.0.0.1", 8080, 1, true, true, true, [], beat);

    private static void Publish(TestStore db, long revision) =>
        db.Versions[Flag] = new(Flag.NamespaceId, Flag.Group, Flag.Name, "text", "body", revision, db.Now);
}
