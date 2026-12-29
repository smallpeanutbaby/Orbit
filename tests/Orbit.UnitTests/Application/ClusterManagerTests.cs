using Orbit.Application.Operations;

namespace Orbit.UnitTests.Application;

public sealed class ClusterManagerTests
{
    private static readonly Deployment Deployment = new("alpha", "one", "local", "1",
        "memory", false, new(15_000, 30_000), 600, 3_000);
    private readonly TestStore _store = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JoinEnsuresPublicNamespaceAndOnlyResetsLeasesInStandaloneMode(bool standalone)
    {
        var node = new ClusterManager(_store, Deployment with { Standalone = standalone });
        await node.Join(default);

        Assert.True(_store.Namespaces.ContainsKey("public"));
        Assert.Equal(standalone, Assert.Single(_store.Sweeps));
        Assert.Equal(_store.Now, _store.Members[Deployment.NodeId].LastSeen);
    }

    [Fact]
    public async Task ExpiredSessionCannotRenewAfterAnotherProcessTakesOver()
    {
        var original = new ClusterManager(_store, Deployment);
        var replacement = new ClusterManager(_store, Deployment);
        await original.Join(default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.Join(default));

        _store.Now += Deployment.NodeTimeoutMs;
        await replacement.Join(default);
        var session = _store.Members[Deployment.NodeId].SessionId;
        _store.Now += Deployment.NodeHeartbeatMs;

        Assert.False(await original.Renew(sweep: true, default));
        Assert.Equal(session, _store.Members[Deployment.NodeId].SessionId);
        Assert.True(await replacement.Renew(sweep: false, default));
        Assert.Equal(_store.Now, _store.Members[Deployment.NodeId].LastSeen);
    }

    [Fact]
    public async Task SummaryCountsOfflineNodesSeparatelyAndRespectsClusterScope()
    {
        var manager = new ClusterManager(_store, Deployment);
        await manager.Join(default);
        var live = _store.Members[Deployment.NodeId];
        await _store.SaveNode(live with { NodeId = "two", LastSeen = 0 });
        await _store.SaveNode(live with { ClusterId = "beta", NodeId = "three" });

        var alpha = new ClusterSummary("alpha", 1, 2);
        Assert.Equal(alpha, Assert.Single(await manager.Clusters(all: false, default)));
        Assert.Equal(new[] { alpha, new ClusterSummary("beta", 1, 1) },
            await manager.Clusters(all: true, default));
    }
}
