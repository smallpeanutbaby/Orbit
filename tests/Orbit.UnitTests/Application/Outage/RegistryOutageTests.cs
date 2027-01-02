using Orbit.Application.Abstractions;
using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;
using Orbit.Domain.Streaming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Outage;

/// <summary>检查数据库中断期间哪些节点可以登记实例、节点之间如何同步，以及恢复后写回的内容。网络故障由 tests/outage.py 验证。</summary>
public sealed class RegistryOutageTests
{
    /// <summary>单个节点在中断期间注册、续约、注销和查询，恢复后数据库与内存一致，并保留原来的操作者。</summary>
    [Fact]
    public async Task SingleNodeKeepsRegisteringAndWritesBack()
    {
        var cluster = new OutageCluster("a");
        await cluster.Register("a", 1);
        await cluster.Register("a", 2);
        await cluster.Round();

        cluster.Store.Down = true;
        var pending = cluster.Register("a", 3);
        await cluster.Settle();
        Assert.Equal(1, (await pending).Weight);
        Assert.True(cluster.Nodes["a"].Outage.IsServing);
        Assert.NotNull(await cluster.Beat("a", 1));
        Assert.Null(await cluster.Beat("a", 9));
        Assert.Equal(5, (await cluster.Register("a", 1, weight: 5, update: true)).Weight);
        Assert.True(await cluster.Remove("a", 2));
        Assert.Equal([1, 3], await cluster.Ports("a"));
        await Assert.ThrowsAsync<Fault>(() => cluster.Register("a", 3));

        cluster.Store.Down = false;
        await cluster.Settle();
        Assert.False(cluster.Nodes["a"].Outage.Status().IsDown);
        cluster.Store.Change(data =>
        {
            Assert.Equal([1, 3], data.Instances.Keys.Select(key => key.Port).Order());
            Assert.Equal(5, data.Instances[OutageCluster.Key(1)].Weight);
            Assert.Equal(["instance.delete", "instance.register", "instance.update"],
                data.AuditLog.Skip(2).Select(entry => entry.Action).Order());
            Assert.All(data.AuditLog, entry => Assert.Equal("web", entry.Actor));
        });
        Assert.Equal([1, 3], await cluster.Ports("a"));
    }

    /// <summary>
    /// 本节点保留的配置可能比客户端从其他节点收到的旧。中断期间已有的监听不变，不接受新的监听。服务订阅不受影响。
    /// </summary>
    [Fact]
    public async Task RefusesNewConfigSubscriptionsWhileDown()
    {
        var cluster = new OutageCluster("a");
        await cluster.Register("a", 1);
        await cluster.Round();
        var node = cluster.Nodes["a"];
        var config = StreamTarget.Config(new("prod", "shop", "flag"));
        var orders = StreamTarget.Service(OutageCluster.Key(1).Service);
        var feed = new ChangeFeed(node, node.Signals, node.Live);
        var limit = TimeSpan.FromSeconds(10);
        using var kept = feed.Observe("alpha", config);
        Assert.True(await kept.WaitAsync(limit, default));

        cluster.Store.Down = true;
        await cluster.Settle();
        using var late = feed.Observe("alpha", config);
        await Assert.ThrowsAsync<StorageUnavailableException>(() => late.WaitAsync(limit, default));
        using var service = feed.Observe("alpha", orders);
        Assert.True(await service.WaitAsync(limit, default));
        Assert.Equal(1, Assert.Single(service[orders].Hosts).Port);
        Assert.False(await kept.WaitAsync(TimeSpan.FromSeconds(1), default));
    }

    /// <summary>崩溃后重新启动的节点不能延长旧记录，否则等不到它到期，也不能用旧记录与其他节点通信。</summary>
    [Fact]
    public async Task RestartedNodeLeavesTheOldRecordAlone()
    {
        var cluster = new OutageCluster("a", "b");
        await cluster.Settle();
        Assert.NotNull(cluster.Nodes["a"].Outage.Pair("b"));
        cluster.Restart("a");
        cluster.Advance(9000);
        await cluster.Settle();
        Assert.Null(cluster.Nodes["a"].Outage.Pair("b"));
        cluster.Store.Change(data => Assert.Equal(9000, data.Members["b"].LastSeen - data.Members["a"].LastSeen));
    }

    /// <summary>持久实例以数据库为准，中断期间可以查询，不能新增、修改或注销。</summary>
    [Fact]
    public async Task PersistentInstancesStayReadOnly()
    {
        var cluster = new OutageCluster("a");
        await cluster.Register("a", 1, ephemeral: false);
        await cluster.Round();
        cluster.Store.Down = true;
        await Assert.ThrowsAsync<IOException>(() => cluster.Nodes["a"].Registry.Override(new("alpha", "web"),
            [new(OutageCluster.Key(1), new(null, false, null, null, null), null)], default));
        await cluster.Settle("a").WaitAsync(TimeSpan.FromSeconds(10));
        var refused = new[]
        {
            () => cluster.Register("a", 2, ephemeral: false),
            () => cluster.Register("a", 1, ephemeral: false, weight: 3, update: true),
            (Func<Task>)(() => cluster.Remove("a", 1))
        };
        foreach (var write in refused)
            Assert.Equal(Failure.Unavailable, (await Assert.ThrowsAsync<Fault>(write)).Kind);
        Assert.Equal([1], await cluster.Ports("a"));
        Assert.Equal(0, cluster.Nodes["a"].Outage.Status().Unsaved);
    }

    /// <summary>只有一次访问失败而数据库仍然可用时，照常报告错误，不改用内存。</summary>
    [Fact]
    public async Task OneFailedCallIsReported()
    {
        var cluster = new OutageCluster("a");
        await cluster.Round();
        var store = new Orbit.Application.Outage.RegistryStore(cluster.Nodes["a"], cluster.Nodes["a"].Outage, cluster.Nodes["a"].Server);
        await Assert.ThrowsAsync<IOException>(() => store.Read<int>("alpha", _ => throw new IOException("连接中断"), default));
        Assert.False(cluster.Nodes["a"].Outage.Status().IsDown);
    }

    /// <summary>只有自己断开时不能用内存回答，否则同一个服务在不同节点上会看到不同的实例。</summary>
    [Fact]
    public async Task NodeDoesNotServeWhileAnotherNodeHasTheDatabase()
    {
        var cluster = new OutageCluster("a", "b", "c");
        await cluster.Round();
        cluster.Nodes["a"].Cut = true;
        var pending = cluster.Register("a", 1);
        await cluster.Settle("a");
        await Assert.ThrowsAsync<StorageUnavailableException>(() => pending);
        Assert.Equal("其他节点仍能访问数据库", cluster.Nodes["a"].Outage.Status().Obstacle);
        Assert.False(cluster.Nodes["b"].Outage.Status().IsDown);

        cluster.Nodes["a"].Cut = false;
        await cluster.Settle("a");
        await cluster.Register("a", 1);
        Assert.Equal([1], await cluster.Ports("b"));
    }

    /// <summary>变更在返回前已经同步到其他节点。联系不上多数节点的一方停止回答，恢复联系后补齐。</summary>
    [Fact]
    public async Task MajorityServesAndIsolatedNodeCatchesUp()
    {
        var cluster = new OutageCluster("a", "b", "c");
        await cluster.Register("a", 1);
        await cluster.Round();
        cluster.Store.Down = true;
        var pending = cluster.Register("a", 2);
        await cluster.Settle();
        await pending;
        foreach (var node in cluster.Nodes.Keys) Assert.Equal([1, 2], await cluster.Ports(node));

        cluster.Isolate("c");
        await cluster.Round();
        await cluster.Register("a", 3);
        Assert.Equal([1, 2, 3], await cluster.Ports("b"));
        await Assert.ThrowsAsync<StorageUnavailableException>(() => cluster.Ports("c"));
        Assert.Equal("联系不上多数节点", cluster.Nodes["c"].Outage.Status().Obstacle);
        Assert.Empty(cluster.Nodes["a"].Outage.Status().Unreachable);
        cluster.Advance(5000);
        Assert.Equal(["c"], cluster.Nodes["a"].Outage.Status().Unreachable.Select(peer => peer.NodeId));

        cluster.Isolate("c", false);
        await cluster.Settle();
        Assert.Equal([1, 2, 3], await cluster.Ports("c"));
        // 同一实例先后在不同节点上修改，以较晚的为准。
        await cluster.Register("a", 3, weight: 7, update: true);
        await cluster.Register("c", 3, weight: 9, update: true);

        cluster.Store.Down = false;
        await cluster.Settle();
        cluster.Store.Change(data =>
        {
            Assert.Equal([1, 2, 3], data.Instances.Keys.Select(key => key.Port).Order());
            Assert.Equal(9, data.Instances[OutageCluster.Key(3)].Weight);
        });
        Assert.All(cluster.Nodes.Values, node => Assert.Equal((false, 0), (node.Outage.Status().IsDown, node.Outage.Status().Unsaved)));
    }

    /// <summary>能发出消息却收不到任何消息的节点不能回答，其他节点不受影响。</summary>
    [Fact]
    public async Task NodeThatHearsNobodyStops()
    {
        var cluster = new OutageCluster("a", "b", "c");
        await cluster.Round();
        cluster.Store.Down = true;
        var pending = cluster.Ports("c");
        await cluster.Settle();
        await pending;
        cluster.Mute("c");
        for (var second = 0; second < 7; second++)
        {
            cluster.Advance(1000);
            await cluster.Round();
        }
        await cluster.Register("a", 1);
        Assert.Equal([1], await cluster.Ports("b"));
        await Assert.ThrowsAsync<StorageUnavailableException>(() => cluster.Ports("c"));
    }

    /// <summary>节点收不到其他节点的消息时，不能把别处仍在续约的实例当作失联，租约比停止回答的时间短也一样。</summary>
    [Fact]
    public async Task MissingMessagesAreNotSilence()
    {
        var cluster = new OutageCluster("a", "b", "c") { Lease = new(1800, 4500) };
        await cluster.Register("a", 1);
        await cluster.Round();
        cluster.Store.Down = true;
        var pending = cluster.Ports("c");
        await cluster.Settle();
        Assert.Equal([1], await pending);
        cluster.Mute("c");
        for (var second = 0; second < 5; second++)
        {
            cluster.Advance(1000);
            await cluster.Beat("a", 1);
            await cluster.Round();
            Assert.Equal([1], await cluster.Ports("c"));
        }
        cluster.Advance(1000);
        await Assert.ThrowsAsync<StorageUnavailableException>(() => cluster.Ports("c"));
        cluster.Mute(null);
        await cluster.Settle();
        Assert.NotNull(await cluster.Beat("c", 1));
        // 收到全部消息之后仍然没有心跳，才判断为失联。
        for (var second = 0; second < 6; second++)
        {
            cluster.Advance(1000);
            await cluster.Round();
        }
        foreach (var node in cluster.Nodes.Keys) Assert.Empty(await cluster.Ports(node, healthy: false));
    }

    /// <summary>重新连通后只收到一个节点的消息时，可能还缺少另一个节点受理的注册，收齐之后才能回答。</summary>
    [Fact]
    public async Task RejoinedNodeWaitsForEveryReachableNode()
    {
        var cluster = new OutageCluster("a", "b", "c");
        await cluster.Round();
        cluster.Store.Down = true;
        var pending = cluster.Ports("c");
        await cluster.Settle();
        await pending;
        cluster.Mute("c");
        for (var second = 0; second < 7; second++)
        {
            cluster.Advance(1000);
            await cluster.Round();
        }
        await cluster.Register("b", 1);
        cluster.Mute(null);
        cluster.Sever("b", "c");
        await cluster.Settle();
        await Assert.ThrowsAsync<StorageUnavailableException>(() => cluster.Ports("c"));
        Assert.Equal("还没有收齐其他节点的登记", cluster.Nodes["c"].Outage.Status().Obstacle);
        cluster.Sever("b", "c", false);
        await cluster.Settle();
        Assert.Equal([1], await cluster.Ports("c"));
    }

    /// <summary>两个节点只是互相断开时，它们停止回答，由能联系上双方的节点继续。</summary>
    [Fact]
    public async Task OnlyTheNodeThatReachesEveryoneServesAfterAPartialCut()
    {
        var cluster = new OutageCluster("a", "b", "c");
        await cluster.Round();
        cluster.Store.Down = true;
        var pending = cluster.Ports("c");
        await cluster.Settle();
        await pending;
        cluster.Sever("b", "c");
        cluster.Sever("c", "b");
        for (var second = 0; second < 13; second++)
        {
            cluster.Advance(1000);
            await cluster.Round();
        }
        await cluster.Register("a", 1);
        Assert.Equal([1], await cluster.Ports("a"));
        foreach (var node in new[] { "b", "c" }) await Assert.ThrowsAsync<StorageUnavailableException>(() => cluster.Ports(node));
        cluster.Sever("b", "c", false);
        cluster.Sever("c", "b", false);
        await cluster.Settle();
        foreach (var node in cluster.Nodes.Keys) Assert.Equal([1], await cluster.Ports(node));
    }

    /// <summary>一个节点崩溃后没有节点能联系上它，其余节点不中断地继续回答。</summary>
    [Fact]
    public async Task OthersKeepServingAfterANodeCrashes()
    {
        var cluster = new OutageCluster("a", "b", "c");
        await cluster.Register("a", 1);
        await cluster.Round();
        cluster.Store.Down = true;
        var pending = cluster.Ports("a");
        await cluster.Settle();
        await pending;
        cluster.Isolate("c");
        for (var second = 0; second < 15; second++)
        {
            cluster.Advance(1000);
            await cluster.Beat("a", 1);
            await cluster.Round("a", "b");
            foreach (var node in new[] { "a", "b" }) Assert.Equal([1], await cluster.Ports(node));
        }
    }

    /// <summary>最后几秒的变更很多时分成几条消息，全部收到之后才能回答。</summary>
    [Fact]
    public async Task ManyRecentChangesArriveBeforeTheFirstAnswer()
    {
        var cluster = new OutageCluster("a", "b");
        await cluster.Round();
        for (var port = 1; port <= 1200; port++) await cluster.Register("a", port);
        await cluster.Round("a");
        cluster.Advance(1000);
        cluster.Store.Down = true;
        var pending = cluster.Ports("b");
        await cluster.Settle();
        Assert.Equal(1200, (await pending).Count);
    }

    /// <summary>两个节点之间断开后都不能确认对方的状态，同时停止回答，不会各自登记。</summary>
    [Fact]
    public async Task TwoSeparatedNodesBothStop()
    {
        var cluster = new OutageCluster("a", "b");
        await cluster.Round();
        cluster.Store.Down = true;
        cluster.Isolate("b");
        var reads = new[] { cluster.Ports("a"), cluster.Ports("b") };
        await cluster.Settle();
        foreach (var read in reads) await Assert.ThrowsAsync<StorageUnavailableException>(() => read);

        // 主动停止的节点会先告知，留下的节点可以单独继续。
        cluster.Isolate("b", false);
        await cluster.Settle();
        await cluster.Nodes["b"].Outage.LeaveAsync(default);
        cluster.Isolate("b");
        await cluster.Round("a");
        Assert.Empty(await cluster.Ports("a"));
    }

    /// <summary>心跳发到任意节点都有效。收齐全部节点的心跳之后才判断失联，到期的实例会从数据库移除。</summary>
    [Fact]
    public async Task InstancesExpireOnlyWhenEveryHeartbeatIsKnown()
    {
        var cluster = new OutageCluster("a", "b", "c");
        foreach (var port in new[] { 1, 2 }) await cluster.Register("a", port);
        await cluster.Round();
        cluster.Store.Down = true;
        cluster.Isolate("c");
        var pending = cluster.Ports("a");
        await cluster.Settle("a", "b");
        await pending;
        // 没有节点能联系上 c，它不可能在登记实例，不必等待。
        for (var second = 0; second < 40; second += 5)
        {
            cluster.Advance(5000);
            await cluster.Beat("b", 1);
            await cluster.Round("a", "b");
            if (second != 15) continue;
            Assert.Equal([1], await cluster.Ports("a"));
            Assert.Equal([1, 2], await cluster.Ports("a", healthy: false));
        }
        Assert.Equal([1], await cluster.Ports("a", healthy: false));
        Assert.Null(await cluster.Beat("a", 2));

        cluster.Store.Down = false;
        cluster.Isolate("c", false);
        await cluster.Settle();
        cluster.Store.Change(data =>
        {
            Assert.Equal([1], data.Instances.Keys.Select(key => key.Port));
            Assert.Equal("system:lease", data.AuditLog[^1].Actor);
        });
    }

    /// <summary>中断之前已经失联的实例不会因为中断而恢复为健康，重新收到心跳后才恢复。</summary>
    [Fact]
    public async Task SilentInstancesStayUnhealthy()
    {
        var cluster = new OutageCluster("a");
        await cluster.Register("a", 1);
        cluster.Advance(16_000);
        await cluster.Register("a", 2);
        await cluster.Round();
        cluster.Store.Down = true;
        var pending = cluster.Ports("a");
        await cluster.Settle();
        Assert.Equal([2], await pending);
        await cluster.Beat("a", 1);
        Assert.Equal([1, 2], await cluster.Ports("a"));
    }

    /// <summary>先恢复的节点可能已经受理了更新的变更，后恢复的节点不能用旧内容覆盖。</summary>
    [Fact]
    public async Task OlderChangesDoNotOverwriteTheDatabase()
    {
        var cluster = new OutageCluster("a", "b");
        await cluster.Round();
        cluster.Store.Down = true;
        var pending = cluster.Register("a", 1);
        await cluster.Settle();
        await pending;
        cluster.Store.Down = false;
        await cluster.Settle("a");
        cluster.Advance(1000);
        await cluster.Register("a", 1, weight: 8, update: true);
        cluster.Advance(1000);
        await cluster.Settle("b");
        cluster.Store.Change(data => Assert.Equal(8, data.Instances[OutageCluster.Key(1)].Weight));
    }

    /// <summary>中断前最后几秒的变更可能只有一个节点看到，也可能在主备切换时丢失，都要补齐。</summary>
    [Fact]
    public async Task RecentChangesReachEveryNodeAndTheDatabase()
    {
        var cluster = new OutageCluster("a", "b");
        await cluster.Round();
        await cluster.Register("a", 1);
        await cluster.Round("a");
        cluster.Advance(1000);
        cluster.Store.Down = true;
        var pending = cluster.Ports("b");
        await cluster.Settle();
        Assert.Equal([1], await pending);

        // 切换到的备库没有收到最后一次提交。
        cluster.Store.Change(data =>
        {
            data.Instances.Clear();
            data.AuditLog.Clear();
        });
        cluster.Store.Down = false;
        await cluster.Settle();
        cluster.Store.Change(data => Assert.Equal([1], data.Instances.Keys.Select(key => key.Port)));
        Assert.Equal([1], await cluster.Ports("b"));
    }

    /// <summary>超过允许的时长后不再使用内存，避免无限期地使用旧内容。</summary>
    [Fact]
    public async Task CopyExpires()
    {
        var cluster = new OutageCluster("a");
        await cluster.Round();
        cluster.Store.Down = true;
        var pending = cluster.Register("a", 1);
        await cluster.Settle();
        await pending;
        cluster.Advance(30 * 60_000);
        await Assert.ThrowsAsync<StorageUnavailableException>(() => cluster.Ports("a"));
        Assert.Equal("没有可用的登记副本", cluster.Nodes["a"].Outage.Status().Obstacle);
        // 内存中的变更仍然保留，恢复后写回。
        cluster.Store.Down = false;
        await cluster.Settle();
        cluster.Store.Change(data => Assert.Single(data.Instances));
    }
}
