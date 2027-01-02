using Orbit.Application.Abstractions;
using Orbit.Application.Caching;
using Orbit.Application.Configuration;
using Orbit.Application.Naming;
using Orbit.Application.Streaming;
using Orbit.Domain.Auditing;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Caching;

/// <summary>检查内存中的内容何时可用、何时失效。多个节点和真实数据库由 tests/caching.py 验证。</summary>
public sealed class ReadCacheTests
{
    private static readonly UserScope Scope = new("alpha", "web");
    private static readonly ConfigKey Key = new("prod", "shop", "color");
    private static readonly ServiceKey Service = new("prod", "shop", "orders");
    private readonly TestStore _store = new();
    private readonly StreamSignal _signals = new();
    private readonly ManualClock _clock = new();
    private readonly ReadCache _cache;
    private readonly ConfigurationCenter _center;
    private readonly Registry _registry;

    public ReadCacheTests()
    {
        _cache = Cache(1 << 20);
        _center = new(_store, new ChangeFeed(_store, _signals), cache: _cache);
        _registry = new(_store, _cache);
        Publish(Key, "blue");
    }

    private ReadCache Cache(long bytes) => new(_store,
        new("alpha", "a", "http://a", "1", "PostgreSQL", false, new LeasePolicy(15_000, 30_000), 2000, 10_000), new(bytes), _signals, _clock);

    // 模拟其他节点的提交，只留下审计，不通知本机。
    private void Publish(ConfigKey key, string content)
    {
        _store.Versions[key] = new(key.NamespaceId, key.Group, key.Name, "text", content, _store.AuditLog.Count + 1, 1);
        _ = _store.Audit(key.NamespaceId, "config.publish", $"{key.Group}/{key.Name}", "alice");
    }

    private void Notify(string action, string target) => _signals.Notify("alpha", "prod", [new("prod", action, target)]);

    // 与接口的处理顺序相同，返回正文以及是否由内存响应。
    private async Task<(string Content, bool FromMemory)> Read(ConfigKey key, ConfigReader? reader = null, string cluster = "alpha")
    {
        var scope = Scope with { ClusterId = cluster };
        return _center.Recent(scope, key) is { } held ? (held.Content, true)
            : ((await _center.Get(scope, key, default, reader, keep: true)).Content, false);
    }

    private async Task<(string Ports, bool FromMemory)> Find(InstanceFilter? filter = null)
    {
        var before = _store.Reads;
        var found = await _registry.Discover(Scope, Service, filter ?? new([], false), default, recent: true);
        return (string.Join(',', found.Items.Select(item => item.Host.Port)), _store.Reads == before);
    }

    private Instance Register(int port, bool ephemeral = true, bool healthy = true, string zone = "east")
    {
        var host = new Instance(Service.NamespaceId, Service.GroupName, Service.ServiceName, zone, "10.0.0.1", port, 1, true, healthy, ephemeral,
            [], _store.Now);
        _store.Instances[host.Identity()] = host;
        return host;
    }

    // 第一次读取只登记命名空间，核对之后读到的内容才能保留。
    private async Task Warm()
    {
        await Read(Key);
        await _cache.CheckAsync(default);
        Assert.False((await Read(Key)).FromMemory);
        Assert.Equal((_store.Versions[Key].Content, true), await Read(Key));
    }

    /// <summary>首次核对之前没有判断依据，读到的内容不保留。没有声明可以接受的读取始终访问数据库。</summary>
    [Fact]
    public async Task OnlyCheckedContentIsServedAndStrictReadsSkipIt()
    {
        Assert.Equal(("blue", false), await Read(Key));
        Assert.Equal(("blue", false), await Read(Key));
        await _cache.CheckAsync(default);
        Assert.Equal(("blue", false), await Read(Key));
        Assert.Equal(("blue", true), await Read(Key));

        Publish(Key, "green");
        Assert.Equal("green", (await _center.Get(Scope, Key, default)).Content);
        Assert.Equal((1, 3), (_cache.Hits, _cache.Misses));
        Assert.Equal(1, _cache.Measure().Items);
    }

    /// <summary>本节点提交后立即失效，不必等待核对。只影响发生变更的配置。</summary>
    [Fact]
    public async Task LocalCommitInvalidatesOnlyWhatChanged()
    {
        var other = Key with { Name = "size" };
        Publish(other, "large");
        await Warm();
        await Read(other);

        Publish(Key, "green");
        Notify("config.publish", "shop/color");
        Assert.Equal(("green", false), await Read(Key));
        Assert.Equal(("green", true), await Read(Key));
        Assert.Equal(("large", true), await Read(other));
    }

    /// <summary>读取期间发生的变更使这次读取的结果不能保留，否则旧内容会一直返回。</summary>
    [Fact]
    public async Task ReadStartedBeforeTheCommitIsNotKept()
    {
        await Warm();
        Notify("config.publish", "shop/color");
        var gate = new TaskCompletionSource();
        _store.ReadGate = gate.Task;
        var reading = Read(Key);
        Notify("config.publish", "shop/color");
        gate.SetResult();
        Assert.Equal(("blue", false), await reading);
        Assert.Equal(("blue", false), await Read(Key));
        Assert.Equal(("blue", true), await Read(Key));
    }

    /// <summary>其他节点的提交在下一次核对时失效，超过 1 秒没有核对的内容不再使用。</summary>
    [Fact]
    public async Task OtherNodesAreNoticedByTheCheckAndContentExpiresWithoutIt()
    {
        await Warm();
        Publish(Key, "green");
        Assert.Equal(("blue", true), await Read(Key));
        await _cache.CheckAsync(default);
        Assert.Equal(("green", false), await Read(Key));

        _clock.Advance(ReadCache.Freshness);
        Assert.True((await Read(Key)).FromMemory);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False((await Read(Key)).FromMemory);
        // 内容本身没有变更，核对之后可以继续使用。
        await _cache.CheckAsync(default);
        Assert.True((await Read(Key)).FromMemory);
        // 直接修改数据库不留审计，10 秒后重新读取。
        _store.Versions[Key] = _store.Versions[Key] with { Content = "manual" };
        _clock.Advance(TimeSpan.FromSeconds(10));
        await _cache.CheckAsync(default);
        Assert.Equal(("manual", false), await Read(Key));
    }

    /// <summary>核对失败时丢弃全部内容。恢复后变更位置可能变小，同样不能沿用。</summary>
    [Fact]
    public async Task FailedCheckAndRestoredDatabaseDropEverything()
    {
        await Warm();
        var failure = new TaskCompletionSource();
        failure.SetException(new IOException("数据库不可用"));
        _store.ReadGate = failure.Task;
        await Assert.ThrowsAsync<IOException>(() => _cache.CheckAsync(default));
        _store.ReadGate = null;
        Assert.Equal(0, _cache.Measure().Items);

        await Warm();
        _store.AuditLog.Clear();
        _store.Versions[Key] = _store.Versions[Key] with { Content = "restored" };
        await _cache.CheckAsync(default);
        Assert.Equal(("restored", false), await Read(Key));
    }

    /// <summary>
    /// 切换到缺少最近提交的备库后又有新的写入，编号会追上甚至超过原来的位置，只比较大小发现不了。
    /// 上次核对过的变更不再存在时，全部重新读取。
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task LostCommitIsNoticedEvenIfLaterChangesCatchUp(int later)
    {
        Publish(Key, "lost");
        await Warm();
        var lost = _store.AuditLog[^1];
        _store.AuditLog.Remove(lost);
        _store.Versions[Key] = _store.Versions[Key] with { Content = "kept" };
        for (var i = 0; i <= later; i++)
            _store.AuditLog.Add(lost with { Id = lost.Id + i, Target = "shop/size", CreatedAt = lost.CreatedAt + 5 });
        await _cache.CheckAsync(default);
        Assert.Equal(("kept", false), await Read(Key));
    }

    /// <summary>切换期间，连接池中可能还有通向旧主库的连接。读到的数据早于已经核对过的变更时不保留。</summary>
    [Fact]
    public async Task ContentFromTheOldPrimaryIsNotKept()
    {
        Publish(Key, "green");
        await Warm();
        Notify("config.publish", "shop/color");
        var newest = _store.AuditLog[^1];
        _store.AuditLog.Remove(newest);
        _store.Versions[Key] = _store.Versions[Key] with { Content = "blue" };
        Assert.Equal(("blue", false), await Read(Key));

        _store.AuditLog.Add(newest);
        _store.Versions[Key] = _store.Versions[Key] with { Content = "green" };
        await _cache.CheckAsync(default);
        Assert.Equal(("green", false), await Read(Key));
        Assert.Equal(("green", true), await Read(Key));
    }

    /// <summary>整机挂起时单调时钟停止，恢复后按系统时间判断。核对之后也不能沿用，挂起期间租约可能已经到期。</summary>
    [Fact]
    public async Task ContentIsNotUsedAfterTheMachineWasSuspended()
    {
        await Warm();
        _clock.Suspend(TimeSpan.FromMinutes(5));
        Assert.False((await Read(Key)).FromMemory);
        await _cache.CheckAsync(default);
        Assert.False((await Read(Key)).FromMemory);
        Assert.True((await Read(Key)).FromMemory);
    }

    /// <summary>灰度期间每个客户端可能得到不同的版本，因此始终读取数据库。结束后恢复使用内存。</summary>
    [Fact]
    public async Task CanaryIsNeverServedFromMemory()
    {
        await Warm();
        var targets = CanaryTargets.Create(null, new Dictionary<string, string?[]?> { ["group"] = ["test"] });
        var release = ConfigRelease.Submit(new(Key, "text", "gold", _store.Versions[Key].Revision), _store.Versions[Key], null, "alice", 1, targets, 50);
        release = (await _store.ReleaseCommands.Add(release)).Decide("approve", "bob", 2);
        await _store.ReleaseCommands.Update(release);
        Notify("release.approve", "shop/color#1");

        var tester = new ConfigReader("web-1", null, ClientLabels.Parse("group=test"));
        Assert.Equal(("gold", false), await Read(Key, tester));
        Assert.Equal(("blue", false), await Read(Key));
        Assert.Equal(("gold", false), await Read(Key, tester));
    }

    /// <summary>审计目标带有编号或实例地址，名称本身也可以含有分隔符。相关的内容都要失效，写法相同的不同配置不能混用。</summary>
    [Theory]
    [InlineData("config.restore", "a/b#c/d#7", "a/b#c", "d")]
    [InlineData("config.publish", "a/b#c/d", "a", "b#c/d")]
    [InlineData("release.approve", "a/b/c#12", "a/b", "c")]
    [InlineData("namespace.delete", "prod", "a", "b")]
    public async Task EveryAuditFormInvalidatesItsConfig(string action, string target, string group, string name)
    {
        var key = new ConfigKey("prod", group, name);
        Publish(key, "old");
        await Warm();
        await Read(key);
        Assert.Equal(("old", true), await Read(key));
        _store.Versions[key] = _store.Versions[key] with { Content = "new" };
        Notify(action, target);
        Assert.Equal(("new", false), await Read(key));
    }

    /// <summary>分组和名称的分界不同但拼写相同的两个配置，不能互相返回对方的内容。</summary>
    [Fact]
    public async Task KeysWithTheSameTextDoNotMix()
    {
        ConfigKey left = new("prod", "a/b", "c"), right = new("prod", "a", "b/c");
        Publish(left, "left");
        Publish(right, "right");
        await Warm();
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("left", (await Read(left)).Content);
            Assert.Equal("right", (await Read(right)).Content);
        }
    }

    /// <summary>不存在的配置、其他集群和其他命名空间的内容都不保留。没有人读取一分钟后全部移除。</summary>
    [Fact]
    public async Task NothingIsKeptForMissingConfigsOtherClustersOrIdleNames()
    {
        await Warm();
        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<Fault>(() => Read(Key with { Name = "missing" }));
        Publish(Key with { Name = "missing" }, "created");
        Assert.Equal("created", (await Read(Key with { Name = "missing" })).Content);
        Assert.False((await Read(Key, cluster: "beta")).FromMemory);
        Assert.False((await Read(Key, cluster: "beta")).FromMemory);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _cache.CheckAsync(default);
        Assert.Equal((0, 0), _cache.Measure());
        var reads = _store.Reads;
        await _cache.CheckAsync(default);
        Assert.Equal(reads, _store.Reads);
    }

    /// <summary>超出内存上限时移除最久没有读过的内容，过大的内容不保留。</summary>
    [Fact]
    public async Task LeastRecentlyReadContentGoesFirst()
    {
        var cache = Cache(20_000);
        var center = new ConfigurationCenter(_store, new ChangeFeed(_store, _signals), cache: cache);
        ConfigKey[] keys = [.. Enumerable.Range(0, 10).Select(i => Key with { Name = "key-" + i })];
        foreach (var key in keys) Publish(key, new string('x', 1200));
        Publish(Key with { Name = "large" }, new string('x', 3000));
        await center.Get(Scope, keys[0], default, keep: true);
        await cache.CheckAsync(default);
        foreach (var key in keys)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(1));
            await center.Get(Scope, key, default, keep: true);
            Assert.NotNull(center.Recent(Scope, key));
            // 反复读取第一项，它应一直保留。
            Assert.NotNull(center.Recent(Scope, keys[0]));
        }
        await center.Get(Scope, Key with { Name = "large" }, default, keep: true);
        Assert.Null(center.Recent(Scope, Key with { Name = "large" }));
        Assert.Null(center.Recent(Scope, keys[1]));
        Assert.NotNull(center.Recent(Scope, keys[9]));
        Assert.InRange(cache.Measure().Bytes, 1, 20_000);
    }

    /// <summary>健康的实例列表由内存响应，筛选条件照常生效，注册和注销后立即失效。</summary>
    [Fact]
    public async Task HealthyInstancesAreServedUntilTheyChange()
    {
        Register(1);
        Register(2, zone: "west");
        await Find();
        await _cache.CheckAsync(default);
        Assert.Equal(("1,2", false), await Find());
        Assert.Equal(("1,2", true), await Find());
        Assert.Equal(("2", true), await Find(new(["west"], true)));

        Register(3);
        Notify("instance.register", "shop/orders/east/10.0.0.1:3");
        Assert.Equal(("1,2,3", false), await Find());
        Assert.True((await Find()).FromMemory);
        Notify("service.update", "shop/orders");
        Assert.False((await Find()).FromMemory);
    }

    /// <summary>续约和失联都不留审计。到达最早的失联时刻必须重新读取，有实例失联期间始终读取数据库。</summary>
    [Fact]
    public async Task LeaseBoundaryEndsTheEntryAndUnhealthyListsAreNotKept()
    {
        Register(1);
        _store.Now += 9_000;
        Register(2);
        await Find();
        await _cache.CheckAsync(default);
        await Find();
        Assert.True((await Find()).FromMemory);

        // 第一个实例还有 6 秒就会失联，早于 10 秒的最长保留时间。
        async Task Pass(int milliseconds)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
            _store.Now += milliseconds;
            await _cache.CheckAsync(default);
        }
        await Pass(5_999);
        Assert.Equal(("1,2", true), await Find(new([], true)));
        await Pass(1);
        Assert.Equal(("2", false), await Find(new([], true)));
        Assert.Equal(("2", false), await Find(new([], true)));
        // 续约恢复后立即可见。
        Register(1);
        Assert.Equal(("1,2", false), await Find(new([], true)));
    }

    /// <summary>持久实例没有租约，不健康时同样不保留，因为保护阈值可能改变结果。</summary>
    [Fact]
    public async Task UnhealthyPersistentInstanceAlwaysReadsTheDatabase()
    {
        Register(1, ephemeral: false);
        Register(2, ephemeral: false, healthy: false);
        await Find();
        await _cache.CheckAsync(default);
        for (var i = 0; i < 3; i++) Assert.Equal(("1", false), await Find(new([], true)));
    }

    /// <summary>两次核对之间的变更过多时不逐条读取，全部重新读取一次。</summary>
    [Fact]
    public async Task TooManyChangesInvalidateTheWholeNamespace()
    {
        await Warm();
        var (id, last) = (_store.AuditLog.Count, _store.AuditLog[^1]);
        _store.AuditLog.Add(last with { Id = id + 2001, Action = "account.update", Target = "bob" });
        await _cache.CheckAsync(default);
        Assert.False((await Read(Key)).FromMemory);
        Assert.True((await Read(Key)).FromMemory);
        // 与内容无关的变更不影响其他配置。
        _store.AuditLog.Add(last with { Id = id + 2002, Action = "account.update", Target = "bob" });
        await _cache.CheckAsync(default);
        Assert.True((await Read(Key)).FromMemory);
    }

    /// <summary>关闭后不保留内容，也不访问数据库核对。</summary>
    [Fact]
    public async Task DisabledCacheDoesNothing()
    {
        var cache = Cache(0);
        var center = new ConfigurationCenter(_store, new ChangeFeed(_store, _signals), cache: cache);
        await center.Get(Scope, Key, default, keep: true);
        var reads = _store.Reads;
        await cache.CheckAsync(default);
        Assert.Equal(reads, _store.Reads);
        Assert.Null(center.Recent(Scope, Key));
        Assert.Equal((0, 0), cache.Measure());
    }
}
