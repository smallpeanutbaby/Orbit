using System.Diagnostics;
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

    /// <summary>新出现的服务符合模式就推送，没有变化的服务沿用原来的对象。不符合的服务不触发通知。</summary>
    [Fact]
    public async Task PatternFollowsServicesAsTheyAppearAndDisappear()
    {
        var target = Target with { Name = "order*", IsPattern = true };
        Commit(db => Save(db, Host(db.Now)));
        using var view = _feed.Observe(Cluster, target);
        await Next(view);
        var orders = Assert.Single(view[target].Members!);
        Assert.Equal("orders", orders.Key);

        Commit(db => Save(db, Host(db.Now) with { ServiceName = "billing" }));
        Assert.False(await view.WaitAsync(TimeSpan.FromMilliseconds(600), _limit.Token));

        Commit(db => Save(db, Host(db.Now) with { ServiceName = "order-api" }));
        await Next(view);
        Assert.Equal(["order-api", "orders"], view[target].Members!.Keys.ToArray());
        Assert.Same(orders.Value, view[target].Members!["orders"]);

        Commit(db => db.Instances.Remove((Host(0) with { ServiceName = "order-api" }).Identity()));
        await Next(view);
        Assert.Equal("orders", Assert.Single(view[target].Members!).Key);
    }

    /// <summary>到达租约边界时只有相关的服务发生变化，过期的服务从匹配结果中消失。</summary>
    [Fact]
    public async Task PatternFollowsLeaseBoundariesOfEachService()
    {
        var target = Target with { Name = "*", IsPattern = true };
        Commit(db =>
        {
            Save(db, Host(db.Now));
            Save(db, Host(db.Now + 5000) with { ServiceName = "billing" });
        });
        using var view = _feed.Observe(Cluster, target);
        await Next(view);
        var before = view[target].Members!;
        Assert.True(Assert.Single(before["orders"].Hosts).Healthy);

        _store.Change(db => db.Now += db.Lease.UnhealthyAfterMs);
        await Next(view);
        Assert.False(Assert.Single(view[target].Members!["orders"].Hosts).Healthy);
        Assert.Same(before["billing"], view[target].Members!["billing"]);

        _store.Change(db => db.Now += db.Lease.ExpireAfterMs - db.Lease.UnhealthyAfterMs - 4000);
        await Next(view);
        Assert.Equal(["billing", "orders"], view[target].Members!.Keys.ToArray());
        _store.Change(db => db.Now += 4000);
        await Next(view);
        Assert.Equal("billing", Assert.Single(view[target].Members!).Key);
    }

    /// <summary>新建和删除的配置都能通过模式发现，不符合模式的配置不触发通知。</summary>
    [Fact]
    public async Task PatternFollowsNewAndDeletedConfigs()
    {
        var target = new StreamTarget("dev", "shop", StreamTarget.ConfigKind, "app-*.json", true);
        using var view = _feed.Observe(Cluster, target);
        await Next(view);
        Assert.Empty(view[target].Members!);

        var key = Flag with { Name = "app-db.json" };
        Commit(db => Publish(db, key, 1));
        await Next(view);
        Assert.Equal(1, view[target].Members!["app-db.json"].Revision);

        Commit(db => Publish(db, Flag with { Name = "app-db.yaml" }, 2));
        Assert.False(await view.WaitAsync(TimeSpan.FromMilliseconds(600), _limit.Token));

        Commit(db => db.Versions.Remove(key));
        await Next(view);
        Assert.Empty(view[target].Members!);
    }

    /// <summary>接连到达的订阅者共用同一份列表，不必重复编码和压缩。内容一有变化就换成新的。</summary>
    [Fact]
    public async Task SharesTheListBetweenSubscribersArrivingTogether()
    {
        Commit(db => Save(db, Host(db.Now)));
        var filter = new InstanceFilter([], false);
        using var first = _feed.Observe(Cluster, Target);
        await Next(first);
        var list = first[Target].View(filter);
        using var second = _feed.Observe(Cluster, Target);
        await Next(second);
        Assert.Same(list, second[Target].View(filter));

        Commit(db => Save(db, Host(db.Now) with { Ip = "10.0.0.2" }));
        using var third = _feed.Observe(Cluster, Target);
        await Next(third);
        Assert.Equal(2, third[Target].View(filter).Items.Count);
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
        Assert.Empty((await center.Listen(scope, [new(Flag, 2)], 1, _limit.Token)).Items);
        await Next(earlier);
        Assert.Equal(2, earlier[target].Revision);

        var waiting = center.Listen(scope, [new(Flag, 2), new(Flag with { Name = "other" }, 0)], 15_000, _limit.Token);
        await Task.Delay(200, _limit.Token);
        Commit(db => Publish(db, 3));
        _signals.Notify(Cluster, Flag.NamespaceId);
        var found = await waiting;
        Assert.Equal(new[] { new Watch(Flag, 3) }, found.Items);
        Assert.NotNull(found.ChangedAt);
        // 立即返回的差异没有等待过程，不能算作推送延迟。
        Assert.Null((await center.Listen(scope, [new(Flag, 2)], 15_000, _limit.Token)).ChangedAt);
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

    /// <summary>
    /// 延迟从数据库记录的提交时间算起，发现较晚也不会少算。合并的多次变化从第一次算起，取出后重新计时。
    /// </summary>
    [Fact]
    public async Task MeasuresChangesFromTheirCommit()
    {
        using var view = _feed.Observe(Cluster, Target);
        await Next(view);
        Assert.Null(view.TakeChangeTime());

        // 提交发生在 3 秒之前，此后同一空间又有一次提交。
        _store.Change(db =>
        {
            Save(db, Host(db.Now));
            db.Audit("dev", "test.change", "target", "writer");
            db.Now += 1_000;
            db.Audit("dev", "test.change", "other", "writer");
            db.Now += 2_000;
        });
        await Task.Delay(700, _limit.Token);
        Commit(db => Save(db, Host(db.Now) with { Weight = 5 }));
        await Task.Delay(700, _limit.Token);
        await Next(view);
        Assert.InRange(Elapsed(view), 3_700, 6_000);
        Assert.Null(view.TakeChangeTime());

        // 失联没有提交记录，从租约到期算起。
        _store.Change(db => db.Now += 15_500);
        await Next(view);
        Assert.InRange(Elapsed(view), 400, 2_500);
    }

    private static double Elapsed(StreamView view) =>
        Stopwatch.GetElapsedTime(view.TakeChangeTime() ?? throw new InvalidOperationException("没有记录变化时刻。")).TotalMilliseconds;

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

    private static void Publish(TestStore db, long revision) => Publish(db, Flag, revision);

    private static void Publish(TestStore db, ConfigKey key, long revision) =>
        db.Versions[key] = new(key.NamespaceId, key.Group, key.Name, "text", "body", revision, db.Now);
}
