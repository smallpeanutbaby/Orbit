using Orbit.Application.Naming;

namespace Orbit.UnitTests.Application;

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

    [Fact]
    public async Task ExpiredLeaseCannotBeRevivedThroughUpdateOrHeartbeat()
    {
        _store.Now += _store.Lease.ExpireAfterMs;
        Assert.False(await _registry.Beat(Scope, Key, default));
        var error = await Assert.ThrowsAsync<Fault>(() =>
            _registry.Register(Scope, Key, Defaults, update: true, createOnly: false, default));

        Assert.Equal(Failure.Missing, error.Kind);
        Assert.Empty(_store.AuditLog);
        Assert.Empty(await _registry.Discover(Scope, Key.Service, [], false, default));
    }

    [Fact]
    public async Task CreateOnlyRejectsAnActiveInstanceButCanReplaceAnExpiredLease()
    {
        Task<bool> Create() => _registry.Register(Scope, Key, Defaults, update: false, createOnly: true, default);
        var error = await Assert.ThrowsAsync<Fault>(Create);
        Assert.Equal(Failure.Conflict, error.Kind);

        _store.Now += _store.Lease.ExpireAfterMs;
        Assert.True(await Create());
        Assert.Equal(_store.Now, _store.Instances[Key].LastBeat);
        Assert.Equal("instance.register", Assert.Single(_store.AuditLog).Action);
    }

    [Fact]
    public async Task BeatRestoresHealthAndNeverMovesTheTimestampBackwards()
    {
        _store.Now += _store.Lease.UnhealthyAfterMs;
        Assert.False((await _registry.Get(Scope, Key, default)).Healthy);
        Assert.True(await _registry.Beat(Scope, Key, default));
        Assert.True((await _registry.Get(Scope, Key, default)).Healthy);

        var latestBeat = _store.Now;
        _store.Now -= 100;
        Assert.True(await _registry.Beat(Scope, Key, default));
        Assert.Equal(latestBeat, _store.Instances[Key].LastBeat);
    }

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
}
