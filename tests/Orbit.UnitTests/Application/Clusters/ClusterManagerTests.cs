using Orbit.Application.Clusters;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Clusters;

/// <summary>模拟服务端进程加入、接管与统计节点的过程。节点标识允许复用，进程会话必须独立。</summary>
public sealed class ClusterManagerTests
{
    private static readonly Deployment Deployment = new("alpha", "one", "local", "1",
        "memory", false, new(15_000, 30_000), 600, 3_000);
    private readonly TestStore _store = new();

    /// <summary>集群新进程不得清除其他在线节点仍在维护的临时实例，单机启动则应重置临时租约。</summary>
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

    /// <summary>同名节点只能在旧租约到期后接管。旧进程恢复运行时不能覆盖新进程会话。</summary>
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

        Assert.False(await original.OwnsLease(default));
        Assert.True(await replacement.OwnsLease(default));
        Assert.False(await original.Renew(sweep: true, default));
        Assert.Equal(session, _store.Members[Deployment.NodeId].SessionId);
        Assert.True(await replacement.Renew(sweep: false, default));
        Assert.Equal(_store.Now, _store.Members[Deployment.NodeId].LastSeen);
    }

    /// <summary>验证集群摘要同时记录在线数和总数，跨集群统计仅在显式请求时返回。</summary>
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

    /// <summary>管理员不能误删在线成员。离线后退役会移除旧会话并写审计。</summary>
    [Fact]
    public async Task RetirementUsesTheSameLeaseBoundaryAsRenewal()
    {
        var node = new ClusterManager(_store, Deployment);
        await node.Join(default);
        await Assert.ThrowsAsync<Orbit.Domain.Common.Fault>(() => node.Retire(new("alpha", "admin"), "one", default));
        Assert.Empty(_store.AuditLog);
        _store.Now += Deployment.NodeTimeoutMs;
        await node.Retire(new("alpha", "admin"), "one", default);
        Assert.Empty(_store.Members);
        Assert.Equal("node.retire", Assert.Single(_store.AuditLog).Action);
        Assert.False(await node.Renew(false, default));
    }
}
