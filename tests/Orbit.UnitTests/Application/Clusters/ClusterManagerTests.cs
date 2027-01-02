using Orbit.Application.Clusters;
using Orbit.Application.Runtime;
using Orbit.Application.Abstractions;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Clusters;

/// <summary>模拟服务端进程加入、接管与统计节点的过程。节点标识允许复用，进程会话必须独立。</summary>
public sealed class ClusterManagerTests
{
    private static readonly RuntimeOrder Unset = new(RuntimeSettings.Empty, 0);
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
        await node.Join(null, default);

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
        await original.Join(null, default);
        // 旧记录没有变化时等待，到期后接管，不需要重新启动进程。
        var waits = new List<TimeSpan>();
        await replacement.Join(timeout =>
        {
            waits.Add(timeout);
            _store.Now += Deployment.NodeTimeoutMs;
        }, default);
        Assert.Equal(TimeSpan.FromMilliseconds(Deployment.NodeTimeoutMs), Assert.Single(waits));
        var session = _store.Members[Deployment.NodeId].SessionId;
        _store.Now += Deployment.NodeHeartbeatMs;

        Assert.False(await original.OwnsLease(default));
        Assert.True(await replacement.OwnsLease(default));
        Assert.Null(await original.Renew(sweep: true, 0, 0, default));
        Assert.Equal(session, _store.Members[Deployment.NodeId].SessionId);
        Assert.NotNull(await replacement.Renew(sweep: false, 0, 0, default));
        Assert.Equal(_store.Now, _store.Members[Deployment.NodeId].LastSeen);
    }

    /// <summary>等待期间旧记录仍在续约或已由第三个进程接管，说明标识重复，应立即报错而不是继续等待。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsNodeNameThatIsStillInUse(bool renewed)
    {
        await new ClusterManager(_store, Deployment).Join(null, default);
        var live = _store.Members[Deployment.NodeId];
        var changed = renewed ? live with { LastSeen = live.LastSeen + 1 } : live with { SessionId = "other" };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new ClusterManager(_store, Deployment)
            .Join(_ => _store.Members[Deployment.NodeId] = changed, default));
        Assert.Contains("Orbit__NodeId", error.Message);
        Assert.Equal(changed, _store.Members[Deployment.NodeId]);
    }

    /// <summary>进程停止或数据库时间回退时结束等待，不会一直卡在启动阶段。</summary>
    [Fact]
    public async Task TakeoverWaitIsBounded()
    {
        var deployment = Deployment with { NodeTimeoutMs = 600 };
        await new ClusterManager(_store, deployment).Join(null, default);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ClusterManager(_store, deployment).Join(null, default));
        Assert.Contains("数据库服务器的时间", error.Message);

        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ClusterManager(_store, Deployment).Join(_ => stop.Cancel(), stop.Token));
    }

    /// <summary>验证集群摘要同时记录在线数和总数，跨集群统计仅在显式请求时返回。</summary>
    [Fact]
    public async Task SummaryCountsOfflineNodesSeparatelyAndRespectsClusterScope()
    {
        var manager = new ClusterManager(_store, Deployment);
        await manager.Join(null, default);
        var live = _store.Members[Deployment.NodeId];
        await _store.SaveNode(live with { NodeId = "two", LastSeen = 0 });
        await _store.SaveNode(live with { ClusterId = "beta", NodeId = "three" });

        var alpha = new ClusterSummary("alpha", 1, 2);
        Assert.Equal(alpha, Assert.Single(await manager.Clusters(all: false, default)));
        Assert.Equal(new[] { alpha, new ClusterSummary("beta", 1, 1) },
            await manager.Clusters(all: true, default));
    }

    /// <summary>要求只对本次启动有效，重启后恢复接收。没有其他节点可以接收时不迁出。</summary>
    [Fact]
    public async Task DrainFollowsTheSessionAndNeedsAnotherNode()
    {
        UserScope admin = new("alpha", "admin");
        var one = new ClusterManager(_store, Deployment);
        await one.Join(null, default);
        Assert.Equal(new(false, 0, Unset), await one.Renew(false, 12, 0, default));
        Assert.Equal(12, _store.Members["one"].Streams);
        await Rejected(() => one.Drain(admin, "one", true, default), "没有其他在线节点");

        // 旧版本节点不上报连接数，可以接收连接，但不能迁出。
        var old = _store.Members["one"] with { NodeId = "old", SessionId = "s2", Streams = null };
        await _store.SaveNode(old);
        await Rejected(() => one.Drain(admin, "old", true, default), "版本不支持");
        await one.Drain(admin, "one", true, default);
        await one.Drain(admin, "one", true, default);
        Assert.Equal(new(true, 0, Unset), await one.Renew(false, 8, 0, default));
        Assert.True(_store.Members["one"].Draining);

        // 唯一的去处离线后先恢复接收，它回来后继续迁出。
        await _store.SaveNode(old with { LastSeen = 0 });
        Assert.Equal(new(false, 0, Unset), await one.Renew(false, 8, 0, default));
        await Rejected(() => one.Drain(admin, "old", true, default), "已经离线");
        await _store.SaveNode(old);
        Assert.Equal(new(true, 0, Unset), await one.Renew(false, 8, 0, default));
        await one.Drain(admin, "one", false, default);
        Assert.Equal(new(false, 0, Unset), await one.Renew(false, 8, 0, default));
        Assert.Equal(["node.drain", "node.resume"], _store.AuditLog.Select(item => item.Action));

        await one.Drain(admin, "one", true, default);
        _store.Now += Deployment.NodeTimeoutMs;
        var restarted = new ClusterManager(_store, Deployment);
        await restarted.Join(null, default);
        await _store.SaveNode(old with { LastSeen = _store.Now });
        Assert.Equal(new(false, 0, Unset), await restarted.Renew(false, 0, 0, default));
    }

    /// <summary>只有高于平均值的节点迁出，要求只执行一次。正在迁出全部连接和版本过旧的节点不参与。</summary>
    [Fact]
    public async Task BalanceMovesTheSurplusOnce()
    {
        UserScope admin = new("alpha", "admin");
        var one = new ClusterManager(_store, Deployment);
        await one.Join(null, default);
        await Rejected(() => one.Balance(admin, default), "至少需要两个");
        await one.Renew(false, 900, 0, default);
        var member = _store.Members["one"];
        foreach (var (id, streams, drain) in new (string, long?, string?)[] { ("two", 101, null), ("three", 0, null), ("old", null, null), ("leaving", 50, "x") })
            await _store.SaveNode(member with { NodeId = id, SessionId = "x", Streams = streams, DrainSession = drain });

        NodeMove[] expected = [new("one", 900, 566), new("three", 0, 0), new("two", 101, 0)];
        for (var i = 0; i < 2; i++)
            Assert.Equal(expected, (await one.Balance(admin, default)).OrderBy(move => move.NodeId));
        Assert.Equal(new(false, 566, Unset), await one.Renew(false, 900, 0, default));
        Assert.Equal(new(false, 0, Unset), await one.Renew(false, 334, 0, default));
        Assert.All(_store.AuditLog, item => Assert.Equal(("node.balance", "566"), (item.Action, item.Target)));
    }

    private static async Task Rejected(Func<Task> action, string reason)
    {
        var fault = await Assert.ThrowsAsync<Orbit.Domain.Common.Fault>(action);
        Assert.Equal("node_not_movable", fault.Code.Name);
        Assert.Contains(reason, fault.Message);
    }

    /// <summary>管理员不能误删在线成员。离线后退役会移除旧会话并写审计。</summary>
    [Fact]
    public async Task RetirementUsesTheSameLeaseBoundaryAsRenewal()
    {
        var node = new ClusterManager(_store, Deployment);
        await node.Join(null, default);
        await Assert.ThrowsAsync<Orbit.Domain.Common.Fault>(() => node.Retire(new("alpha", "admin"), "one", default));
        Assert.Empty(_store.AuditLog);
        _store.Now += Deployment.NodeTimeoutMs;
        await node.Retire(new("alpha", "admin"), "one", default);
        Assert.Empty(_store.Members);
        Assert.Equal("node.retire", Assert.Single(_store.AuditLog).Action);
        Assert.Null(await node.Renew(false, 0, 0, default));
    }
}
