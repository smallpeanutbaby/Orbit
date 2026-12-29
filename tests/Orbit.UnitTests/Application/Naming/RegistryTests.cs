using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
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
        Assert.Empty(await _registry.Discover(Scope, Key.Service, [], false, default));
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

        var visible = await _registry.Discover(Scope, Key.Service, ["east"], true, default);
        Assert.Equal(Key, Assert.Single(visible).Identity());
    }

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
