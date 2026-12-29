using Orbit.Application.Configuration;

namespace Orbit.UnitTests.Application;

public sealed class ConfigurationCenterTests
{
    private static readonly UserScope Scope = new("alpha", "maintainer");
    private static readonly ConfigKey Key = new("team", "shop", "theme");
    private readonly TestStore _store = new();
    private readonly ConfigurationCenter _center;

    public ConfigurationCenterTests()
    {
        _center = new(_store);
        _store.Versions[Key] = new("team", "shop", "theme", "text", "blue", 7, 1, "a1b2");
    }

    [Fact]
    public async Task StaleWriteAndIdenticalRetryNeitherAppendNorAudit()
    {
        var change = new Change(Key, "text", "green", 6);
        var error = await Assert.ThrowsAsync<Fault>(() => _center.Publish(Scope, change, default));
        Assert.Equal(Failure.Conflict, error.Kind);

        var retry = change with { Content = "blue", ExpectedRevision = 7 };
        Assert.False(await _center.Publish(Scope, retry, default));
        Assert.Empty(_store.Changes);
        Assert.Empty(_store.AuditLog);
    }

    [Theory]
    [InlineData("new value", "config.publish")]
    [InlineData(null, "config.delete")]
    public async Task PublishUsesTheNamespaceWriteGuardAndAuditsActorAndTarget(string? value, string action)
    {
        var change = new Change(Key, "text", value, 7);
        Assert.True(await _center.Publish(Scope, change, default));

        Assert.Equal(Scope.ClusterId, _store.Cluster);
        Assert.Equal(Key.NamespaceId, _store.Guard);
        Assert.Equal(change, Assert.Single(_store.Changes));
        var audit = Assert.Single(_store.AuditLog);
        Assert.Equal((action, "shop/theme", Scope.Actor), (audit.Action, audit.Target, audit.Actor));
    }

    [Fact]
    public async Task ListenerComparesEveryProbeAndTreatsMissingContentAsEmptyDigest()
    {
        var stale = new Watch(Key, "abcd");
        var deleted = new Watch(Key with { DataId = "old" }, "abcd");
        Watch[] watches = [new(Key, "A1B2"), stale, deleted, new(deleted.Key, "")];

        var changed = await _center.Listen(Scope, watches, timeoutMs: 0, default);

        Assert.Equal(new[] { stale, deleted }, changed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(257)]
    public async Task RejectsWatchBatchesOutsideTheSupportedRange(int count)
    {
        var probes = Enumerable.Repeat(new Watch(Key, ""), count).ToArray();
        var error = await Assert.ThrowsAsync<Fault>(() => _center.Listen(Scope, probes, 0, default));
        Assert.Equal(Failure.Invalid, error.Kind);
    }
}
