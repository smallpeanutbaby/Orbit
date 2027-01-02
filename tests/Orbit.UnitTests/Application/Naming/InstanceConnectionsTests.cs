using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Naming;

/// <summary>临时实例的连接断开后，只有确定进程已经退出时才提前移除。</summary>
public sealed class InstanceConnectionsTests
{
    // 服务端会换成自己分配的代次，客户端按注册的结果建立连接。
    private static readonly string Requested = new('a', 32);
    private static readonly UserScope Scope = new("alpha", "worker");
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);
    private readonly TestStore _store = new();
    private readonly ManualClock _clock = new();
    private readonly InstanceConnections _connections;

    public InstanceConnectionsTests()
    {
        _connections = new(_store, new(Grace), _clock);
        for (var port = 8001; port <= 8006; port++) Add(port);
    }

    private static InstanceKey Key(int port) => new(new("team", "shop", "orders"), "east", "127.0.0.1", port);

    private void Add(int port, bool ephemeral = true) => _store.Instances[Key(port)] = Instance.Apply(Key(port), null,
        new(null, null, null, ephemeral, ephemeral ? new() { [InstancePatch.RegistrationKey] = Requested } : null), _store.Now);

    private Task<InstanceConnection> Open(int port) => _connections.Open(Scope, Key(port), Generation(port), default);

    private string Generation(int port) => _store.Instances[Key(port)].Metadata[InstancePatch.RegistrationKey];

    // 数据库时间和节点时钟一起前进。
    private void Advance(TimeSpan time)
    {
        _store.Now += (long)time.TotalMilliseconds;
        _clock.Advance(time);
    }

    /// <summary>等待时间内没有重新连接也没有心跳，实例随即移除并留下审计。</summary>
    [Fact]
    public async Task RemovesTheInstanceAfterTheGracePeriod()
    {
        var connection = await Open(8001);
        Assert.Equal(1, _connections.Count);
        var closing = _connections.Lose(connection);
        Assert.Equal(0, _connections.Count);

        Advance(Grace - TimeSpan.FromMilliseconds(1));
        Assert.False(closing.IsCompleted);
        Assert.Contains(Key(8001), _store.Instances.Keys);
        Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal(DisconnectResult.Removed, await closing);
        Assert.DoesNotContain(Key(8001), _store.Instances.Keys);
        var entry = Assert.Single(_store.AuditLog);
        Assert.Equal(("instance.disconnect", "shop/orders/east/127.0.0.1:8001", "system:connection"),
            (entry.Action, entry.Target, entry.Actor));
    }

    /// <summary>重新连接之后，旧连接的断开不再影响实例。新连接可以在其他节点上。</summary>
    [Fact]
    public async Task KeepsAnInstanceThatReconnectedToAnyNode()
    {
        var closing = _connections.Lose(await Open(8001));
        var other = new InstanceConnections(_store, new(Grace), _clock);
        await other.Open(Scope, Key(8001), Generation(8001), default);
        // 新连接建立后没有其他心跳，依靠连接标识区分。
        _store.Instances[Key(8001)] = _store.Instances[Key(8001)] with { LastBeat = 0 };
        Advance(Grace);

        Assert.Equal(DisconnectResult.Kept, await closing);
        Assert.Contains(Key(8001), _store.Instances.Keys);
        Assert.Empty(_store.AuditLog);
    }

    /// <summary>断开之后仍有心跳，说明进程还在运行，只是连接暂时建立不起来。</summary>
    [Fact]
    public async Task KeepsAnInstanceThatStillSendsHeartbeats()
    {
        var closing = _connections.Lose(await Open(8001));
        Advance(TimeSpan.FromMilliseconds(1));
        Assert.NotNull(await new Registry(_store).Renew(Scope, Key(8001), default));
        Advance(Grace);

        Assert.Equal(DisconnectResult.Kept, await closing);
        Assert.Contains(Key(8001), _store.Instances.Keys);
    }

    /// <summary>已经注销、被持久实例占用或者重新注册过的地址不受旧连接影响。</summary>
    [Fact]
    public async Task IgnoresAnAddressThatNoLongerBelongsToTheConnection()
    {
        var removed = _connections.Lose(await Open(8001));
        var persistent = _connections.Lose(await Open(8002));
        _store.Instances.Remove(Key(8001));
        Add(8002, ephemeral: false);
        for (var port = 8003; port <= 8006; port++) await Open(port);
        Advance(Grace);

        Assert.Equal(DisconnectResult.Kept, await removed);
        Assert.Equal(DisconnectResult.Kept, await persistent);
        Assert.Contains(Key(8002), _store.Instances.Keys);
        Assert.Empty(_store.AuditLog);
    }

    /// <summary>过半的连接同时断开多半是网络中断，少数断开时仍按进程退出处理。</summary>
    [Theory]
    [InlineData(2, DisconnectResult.Removed)]
    [InlineData(3, DisconnectResult.Removed)]
    [InlineData(4, DisconnectResult.Suspicious)]
    [InlineData(6, DisconnectResult.Suspicious)]
    public async Task KeepsInstancesWhenMostConnectionsBreakTogether(int lost, DisconnectResult expected)
    {
        var connections = await Task.WhenAll(Enumerable.Range(8001, 6).Select(Open));
        var closing = connections.Take(lost).Select(_connections.Lose).ToArray();
        Advance(Grace);

        Assert.All(await Task.WhenAll(closing), result => Assert.Equal(expected, result));
        Assert.Equal(expected == DisconnectResult.Removed ? 6 - lost : 6, _store.Instances.Count);
    }

    /// <summary>之前断开的连接不会一直影响后面的判断。</summary>
    [Fact]
    public async Task ForgetsEarlierBreaks()
    {
        var connections = await Task.WhenAll(Enumerable.Range(8001, 6).Select(Open));
        var first = connections.Take(3).Select(_connections.Lose).ToArray();
        Advance(Grace);
        await Task.WhenAll(first);
        Advance(Grace + TimeSpan.FromMilliseconds(1));
        var second = _connections.Lose(connections[3]);
        Advance(Grace);

        Assert.Equal(DisconnectResult.Removed, await second);
    }

    /// <summary>节点停止或迁移连接时只减少计数，不移除实例。等待时间为零时关闭提前移除。</summary>
    [Fact]
    public async Task DoesNothingWhenClosedNormallyOrDisabled()
    {
        await Open(8001);
        _connections.Close();
        Assert.Equal(0, _connections.Count);
        var disabled = new InstanceConnections(_store, new(TimeSpan.Zero), _clock);
        Assert.Equal(DisconnectResult.Kept, await disabled.Lose(await disabled.Open(Scope, Key(8001), Generation(8001), default)));
        Advance(Grace * 2);

        Assert.Contains(Key(8001), _store.Instances.Keys);
    }

    /// <summary>建立连接相当于一次续约。代次不符、持久实例和已经过期的实例不能建立。</summary>
    [Fact]
    public async Task OpeningRenewsTheLeaseAndChecksTheRegistration()
    {
        Advance(TimeSpan.FromMilliseconds(_store.Lease.UnhealthyAfterMs));
        await Open(8001);
        Assert.Equal(_store.Now, _store.Instances[Key(8001)].LastBeat);

        var wrong = await Assert.ThrowsAsync<Fault>(() => _connections.Open(Scope, Key(8002), Requested, default));
        Assert.Equal(ErrorCode.InstanceChanged, wrong.Code);
        Add(8003, ephemeral: false);
        var persistent = await Assert.ThrowsAsync<Fault>(() => _connections.Open(Scope, Key(8003), Requested, default));
        Assert.Equal(ErrorCode.InstanceChanged, persistent.Code);
        Advance(TimeSpan.FromMilliseconds(_store.Lease.ExpireAfterMs));
        Assert.Equal(ErrorCode.InstanceNotFound, (await Assert.ThrowsAsync<Fault>(() => Open(8002))).Code);
        Assert.Equal(1, _connections.Count);
    }

    /// <summary>实例被其他事务占用时单独等待，不影响同时到达的其他连接。</summary>
    [Fact]
    public async Task WaitsForAnInstanceLockedByAnotherTransaction()
    {
        _store.Busy.Add(Key(8001));
        var opened = await Task.WhenAll(Open(8001), Open(8002));

        Assert.Equal(opened.Select(item => item.Id), [_store.Connections[Key(8001)], _store.Connections[Key(8002)]]);
    }
}
