using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Naming;

/// <summary>预置一条有效的临时实例，用可控时钟验证续约、重注册和发现行为。</summary>
public sealed class RegistryTests
{
    private static readonly UserScope Scope = new("alpha", "worker");
    private static readonly InstanceKey Key = new(new("team", "shop", "orders"), "east", "127.0.0.1", 8080);
    private static readonly InstancePatch Defaults = new(null, null, null, null, null);
    private readonly TestStore _store = new();
    private readonly Registry _registry;

    public RegistryTests()
    {
        _registry = new(_store);
        _store.Instances[Key] = Instance.Apply(Key, null, Defaults, _store.Now);
    }

    /// <summary>即使存储中仍有过期记录，心跳与局部更新也不能让实例重新出现。</summary>
    [Fact]
    public async Task ExpiredLeaseCannotBeRevivedThroughUpdateOrHeartbeat()
    {
        _store.Now += _store.Lease.ExpireAfterMs;
        Assert.Null(await _registry.Renew(Scope, Key, default));
        var error = await Assert.ThrowsAsync<Fault>(() =>
            _registry.Register(Scope, Key, Defaults, update: true, default));

        Assert.Equal(Failure.Missing, error.Kind);
        Assert.Empty(_store.AuditLog);
        Assert.Empty((await _registry.Discover(Scope, Key.Service, new([], false), default)).Items);
    }

    /// <summary>只允许新建的注册请求对存活实例报告冲突，对已过期的同一标识创建新租约。</summary>
    [Fact]
    public async Task CreateOnlyRejectsAnActiveInstanceButCanReplaceAnExpiredLease()
    {
        Task<Instance> Create() => _registry.Register(Scope, Key, Defaults, update: false, default);
        var error = await Assert.ThrowsAsync<Fault>(Create);
        Assert.Equal(Failure.Conflict, error.Kind);

        _store.Now += _store.Lease.ExpireAfterMs;
        Assert.Equal(Key, (await Create()).Identity());
        Assert.Equal(_store.Now, _store.Instances[Key].LastBeat);
        Assert.Equal("instance.register", Assert.Single(_store.AuditLog).Action);
    }

    /// <summary>不健康但尚未过期的租约可被心跳恢复。时钟短暂回退时应保留较新的续约时间。</summary>
    [Fact]
    public async Task BeatRestoresHealthAndNeverMovesTheTimestampBackwards()
    {
        _store.Now += _store.Lease.UnhealthyAfterMs;
        Assert.False((await _registry.Get(Scope, Key, default)).Healthy);
        Assert.Equal(_store.Lease.BeatIntervalMs, await _registry.Renew(Scope, Key, default));
        Assert.True((await _registry.Get(Scope, Key, default)).Healthy);

        var latestBeat = _store.Now;
        _store.Now -= 100;
        Assert.Equal(_store.Lease.BeatIntervalMs, await _registry.Renew(Scope, Key, default));
        Assert.Equal(latestBeat, _store.Instances[Key].LastBeat);
    }

    /// <summary>可用区与健康过滤应同时生效，排除其他可用区的健康实例及本区的零权重实例。</summary>
    [Fact]
    public async Task DiscoveryCombinesClusterAndAvailabilityFilters()
    {
        var west = Key with { ClusterName = "west" };
        var zero = Key with { Port = 8081 };
        _store.Instances[west] = Instance.Apply(west, null, Defaults, _store.Now);
        _store.Instances[zero] = Instance.Apply(zero, null, Defaults with { Weight = 0 }, _store.Now);

        var visible = await _registry.Discover(Scope, Key.Service, new(["east"], true), default);
        Assert.Equal(Key, Assert.Single(visible.Items).Host.Identity());
        Assert.False(visible.Protected);
    }

    /// <summary>健康占比低于阈值时返回失联的实例，但不返回停用的实例。其他服务的设置不起作用。</summary>
    [Fact]
    public async Task ProtectionReturnsUnhealthyInstancesOnlyBelowTheThreshold()
    {
        var saved = InstancePort(8081) with { Healthy = false };
        _store.Instances[saved.Identity()] = saved;
        var stopped = InstancePort(8082) with { Healthy = false, Enabled = false };
        _store.Instances[stopped.Identity()] = stopped;
        Task<Discovery> Find() => _registry.Discover(Scope, Key.Service, new([], true), default);

        Assert.Equal([8080], (await Find()).Items.Select(item => item.Host.Port));
        await _registry.Configure(Scope, ServiceSettings.Create(Key.Service with { ServiceName = "other" }, 1, null), default);
        Assert.False((await Find()).Protected);
        // 恰好达到阈值时不保护。
        await _registry.Configure(Scope, ServiceSettings.Create(Key.Service, 0.5, "订单"), default);
        Assert.False((await Find()).Protected);

        await _registry.Configure(Scope, ServiceSettings.Create(Key.Service, 0.6, "订单"), default);
        var guarded = await Find();
        Assert.True(guarded.Protected);
        Assert.Equal([8080, 8081], guarded.Items.Select(item => item.Host.Port));

        Assert.True(await _registry.Reset(Scope, Key.Service, default));
        Assert.False(await _registry.Reset(Scope, Key.Service, default));
        Assert.Equal(0, (await _registry.Settings(Scope, Key.Service, default)).ProtectThreshold);
        Assert.Equal([8080], (await Find()).Items.Select(item => item.Host.Port));
        Assert.Equal("service.delete", _store.AuditLog[^1].Action);
    }

    /// <summary>一批中的错误指出是第几项，重复的实例、跨命名空间和超出数量的批次直接拒绝。</summary>
    [Fact]
    public async Task BatchReportsTheFailingItemAndRejectsInvalidBatches()
    {
        InstanceChange Change(int port) => new(Key with { Port = port }, Defaults, null);
        var error = await Assert.ThrowsAsync<Fault>(() => _registry.RegisterAll(Scope, [Change(8090), Change(8080)], false, default));
        Assert.Equal(ErrorCode.InstanceExists, error.Code);
        Assert.StartsWith("第 2 项：", error.Message);

        var other = new InstanceChange(Key with { Service = Key.Service with { NamespaceId = "prod" } }, Defaults, null);
        InstanceChange[][] invalid = [[], [Change(1), Change(1)], [Change(1), other],
            [.. Enumerable.Range(1, Registry.BatchLimit + 1).Select(Change)]];
        foreach (var batch in invalid)
            Assert.Equal(Failure.Invalid, (await Assert.ThrowsAsync<Fault>(() => _registry.RegisterAll(Scope, batch, false, default))).Kind);

        Assert.Equal(1, await _registry.RemoveAll(Scope, [Change(8080), Change(9999)], default));
        Assert.DoesNotContain(Key, _store.Instances.Keys);
    }

    /// <summary>同时到达的注册、更新和注销共用一个事务。一项出错不影响其他项，同一实例的操作按到达顺序生效。</summary>
    [Fact]
    public async Task MergedWritesKeepIndividualResultsAndOrder()
    {
        var gate = new TaskCompletionSource();
        _store.Gate = gate.Task;
        var first = _registry.Register(Scope, Key with { Port = 1 }, Defaults, false, default);
        await _store.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var exists = _registry.Register(Scope, Key, Defaults, false, default);
        var invalid = _registry.Register(Scope, Key with { Port = 2 }, Defaults with { Weight = -1 }, false, default);
        var added = _registry.Register(Scope with { Actor = "other" }, Key with { Port = 3 }, Defaults, false, default);
        var updated = _registry.Register(Scope, Key with { Port = 3 }, Defaults with { Weight = 7 }, true, default);
        var removed = _registry.Remove(Scope, Key, default);
        var again = _registry.Remove(Scope, Key, default);
        var renewed = _registry.Register(Scope, Key, Defaults with { Weight = 9 }, false, default);
        gate.SetResult();

        await first;
        Assert.Equal(ErrorCode.InstanceExists, (await Assert.ThrowsAsync<Fault>(() => exists)).Code);
        Assert.Equal(ErrorCode.InvalidRequest, (await Assert.ThrowsAsync<Fault>(() => invalid)).Code);
        Assert.Equal(1, (await added).Weight);
        Assert.Equal(7, (await updated).Weight);
        Assert.True(await removed);
        Assert.False(await again);
        Assert.Equal(9, (await renewed).Weight);

        Assert.Equal(2, _store.Writes);
        Assert.Equal([1, 3, 8080], _store.Instances.Keys.Select(key => key.Port).Order());
        Assert.Equal(7, _store.Instances[Key with { Port = 3 }].Weight);
        Assert.Equal(9, _store.Instances[Key].Weight);
        Assert.Equal(["instance.register worker 1", "instance.register other 3", "instance.update worker 3",
            "instance.delete worker 8080", "instance.register worker 8080"],
            _store.AuditLog.Select(entry => $"{entry.Action} {entry.Actor} {entry.Target.Split(':')[^1]}"));
    }

    /// <summary>同时到达的续约共用一个事务。被占用的实例单独等待，过期和设置已变化的实例各自得到结果。</summary>
    [Fact]
    public async Task MergedBeatsSkipBusyInstancesAndKeepIndividualResults()
    {
        InstanceKey busy = Key with { Port = 1 }, expired = Key with { Port = 2 }, plain = Key with { Port = 3 }, changed = Key with { Port = 4 };
        foreach (var key in new[] { busy, expired, plain, changed }) _store.Instances[key] = Instance.Apply(key, null, Defaults, _store.Now);
        _store.Instances[plain] = _store.Instances[plain] with { Ephemeral = false };
        _store.Instances[expired] = _store.Instances[expired] with { LastBeat = 0 };
        _store.Busy.Add(busy);
        var saved = _store.Now;
        _store.Now += 1000;
        var gate = new TaskCompletionSource();
        _store.Gate = gate.Task;
        var first = _registry.Renew(Scope, Key, default);
        await _store.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var beats = new[] { busy, expired, plain, Key }.Select(key => _registry.Renew(Scope, key, default)).ToArray();
        var conflict = _registry.Renew(Scope, changed, default, "old");
        gate.SetResult();

        var interval = _store.Lease.BeatIntervalMs;
        Assert.Equal(interval, await first);
        Assert.Equal([interval, null, interval, interval], await Task.WhenAll(beats));
        Assert.Equal(ErrorCode.InstanceChanged, (await Assert.ThrowsAsync<Fault>(() => conflict)).Code);
        // 两批续约之后，被占用和已经过期的实例各自再确认一次。
        Assert.Equal(4, _store.Writes);
        Assert.Equal([_store.Now, _store.Now, 0, saved, saved],
            new[] { Key, busy, expired, plain, changed }.Select(key => _store.Instances[key].LastBeat));
        Assert.Empty(_store.AuditLog);
    }

    /// <summary>等待写锁期间已经断开的调用方不再注册，否则会留下没有人续约的实例。同一批的其他注册不受影响。</summary>
    [Fact]
    public async Task AbandonedRegistrationsAreNotWritten()
    {
        InstanceKey abandoned = Key with { Port = 1 }, kept = Key with { Port = 2 };
        var gate = new TaskCompletionSource();
        _store.Gate = gate.Task;
        using var caller = new CancellationTokenSource();
        var first = _registry.Register(Scope, abandoned, Defaults, false, caller.Token);
        await _store.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var second = _registry.Register(Scope, kept, Defaults, false, default);
        await caller.CancelAsync();
        gate.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(kept, (await second).Identity());
        Assert.False(_store.Instances.ContainsKey(abandoned));
        Assert.Single(_store.AuditLog);
    }

    /// <summary>同时到达的查询共用一个事务。不同服务和筛选条件各得到自己的列表，不同分组不合并。</summary>
    [Fact]
    public async Task MergedQueriesKeepServicesAndFiltersApart()
    {
        var payments = new ServiceKey("team", "shop", "payments");
        var ill = Key with { ClusterName = "west", Port = 1 };
        _store.Instances[ill] = Instance.Apply(ill, null, Defaults with { Healthy = false, Ephemeral = false }, _store.Now);
        foreach (var key in new[] { new InstanceKey(payments, "east", "127.0.0.2", 2), new(payments, "east", "127.0.0.1", 3) })
            _store.Instances[key] = Instance.Apply(key, null, Defaults, _store.Now);
        var gate = new TaskCompletionSource();
        _store.ReadGate = gate.Task;
        var busy = new List<Task<Discovery>>();
        while (busy.Count < 2)
        {
            busy.Add(_registry.Discover(Scope, Key.Service, new([], false), default));
            await _store.Reading.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var all = _registry.Discover(Scope, Key.Service, new([], false), default);
        var available = _registry.Discover(Scope, Key.Service, new([], true), default);
        var west = _registry.Discover(Scope, Key.Service, new(["west"], false), default);
        var second = _registry.Discover(Scope, payments, new([], true), default);
        var unknown = _registry.Discover(Scope, payments with { ServiceName = "none" }, new([], false), default);
        var elsewhere = _registry.Discover(Scope, payments with { GroupName = "other" }, new([], false), default);
        gate.SetResult();

        (Task<Discovery> Query, int[] Ports)[] expected =
            [(busy[0], [1, 8080]), (all, [1, 8080]), (available, [8080]), (west, [1]), (second, [3, 2]), (unknown, []), (elsewhere, [])];
        foreach (var (query, ports) in expected) Assert.Equal(ports, (await query).Items.Select(item => item.Host.Port));
        Assert.Equal(4, _store.Reads);
    }

    private Instance InstancePort(int port) => Instance.Apply(Key with { Port = port }, null, Defaults, _store.Now);

    /// <summary>旧注册者续约时的状态冲突不能延长新注册者的租期。</summary>
    [Fact]
    public async Task ConditionalHeartbeatChecksBeforeExtendingLease()
    {
        var host = _store.Instances[Key];
        _store.Now += 250;
        var fault = await Assert.ThrowsAsync<Fault>(() => _registry.Renew(Scope, Key, default, "old"));
        Assert.Equal(Failure.Conflict, fault.Kind);
        Assert.Equal(host.LastBeat, _store.Instances[Key].LastBeat);
        Assert.NotNull(await _registry.Renew(Scope, Key, default, host.StateTag));
    }

    /// <summary>禁用、重建和探活并发时，旧的请求不能把健康标记落在新对象上。</summary>
    [Fact]
    public async Task ProbeResultsRespectRegistrationAndOnlyAuditTransitions()
    {
        var host = _store.Instances[Key];
        Assert.False(await _registry.RecordHealth("alpha", host, false, default));
        var persisted = host with { Ephemeral = false };
        _store.Instances[Key] = persisted;
        Assert.False(await _registry.RecordHealth("alpha", persisted with { LastBeat = 1 }, false, default));
        Assert.True(await _registry.RecordHealth("alpha", persisted, false, default));
        Assert.False(await _registry.RecordHealth("alpha", persisted, false, default));
        Assert.False(_store.Instances[Key].Healthy);
        Assert.Equal("system:health", Assert.Single(_store.AuditLog).Actor);
    }
}
