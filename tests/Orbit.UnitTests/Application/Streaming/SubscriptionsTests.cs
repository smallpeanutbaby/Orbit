using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Streaming;
using Orbit.Domain.Naming;
using Orbit.Domain.Streaming;

namespace Orbit.UnitTests.Application.Streaming;

/// <summary>验证大量连接同时到达时成批登记和移除，中途离开的连接不会留在目录中。</summary>
public sealed class SubscriptionsTests
{
    private readonly Storage _storage = new();
    private readonly Subscriptions _subscriptions;

    public SubscriptionsTests() => _subscriptions = new(_storage, new Deployment("alpha", "node-1", "http://node-1",
        "0.0.0", "SQLite", false, new LeasePolicy(15_000, 30_000), 1000, 3000));

    /// <summary>第一批执行期间到达的连接合并写入，每批数量有上限。</summary>
    [Fact]
    public async Task CombinesConcurrentWrites()
    {
        var first = Open();
        await _storage.Started.WaitAsync(TimeSpan.FromSeconds(5));
        var waiting = Enumerable.Range(0, 1200).Select(_ => Open()).ToArray();
        _storage.Release.Release(100);
        var leases = await Task.WhenAll(waiting.Append(first));

        Assert.Equal([1, 500, 500, 200], _storage.Batches);
        Assert.Equal(1201, _storage.Active.Count);
        await Task.WhenAll(leases.Select(lease => _subscriptions.Close(lease, default)));
        Assert.Empty(_storage.Active);
        Assert.InRange(_storage.Batches.Count, 5, 40);
    }

    /// <summary>客户端在写入期间断开时，提交后立即移除记录。其他连接不受影响。</summary>
    [Fact]
    public async Task RemovesConnectionsThatLeftWhileRegistering()
    {
        using var cancel = new CancellationTokenSource();
        var abandoned = Open(cancel.Token);
        await _storage.Started.WaitAsync(TimeSpan.FromSeconds(5));
        var kept = Open();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        _storage.Release.Release(100);
        var lease = await kept;
        for (var i = 0; i < 100 && _storage.Active.Count != 1; i++) await Task.Delay(20);
        Assert.Equal(lease.Id, Assert.Single(_storage.Active));
    }

    /// <summary>写入失败时同批的连接都收到错误，之后的登记重新开始。</summary>
    [Fact]
    public async Task ReportsFailuresAndRecovers()
    {
        _storage.Release.Release(100);
        _storage.Down = true;
        await Assert.ThrowsAsync<IOException>(() => Open());
        _storage.Down = false;
        await Open();
        Assert.Single(_storage.Active);
    }

    private Task<StreamLease> Open(CancellationToken ct = default) => _subscriptions.Open(new UserScope("alpha", "reader"),
        new StreamClient(null, null), "sse", [StreamTarget.Service(new("dev", "shop", "orders"))], ct);

    private sealed class Storage : IStreamStore
    {
        internal readonly SemaphoreSlim Started = new(0);
        internal readonly SemaphoreSlim Release = new(0);
        internal readonly List<int> Batches = [];
        internal readonly HashSet<string> Active = [];
        internal volatile bool Down;

        public Task Register(IReadOnlyCollection<StreamLease> leases, CancellationToken ct) => Write(leases, id => Active.Add(id));

        public Task Remove(IReadOnlyCollection<StreamLease> leases, CancellationToken ct) => Write(leases, id => Active.Remove(id));

        private async Task Write(IReadOnlyCollection<StreamLease> leases, Func<string, bool> change)
        {
            Started.Release();
            await Release.WaitAsync();
            if (Down) throw new IOException("数据库不可用");
            lock (Active)
            {
                Batches.Add(leases.Count);
                Assert.All(leases, lease => Assert.True(change(lease.Id)));
            }
        }

        public Task<IReadOnlySet<string>> Renew(IReadOnlyCollection<string> leases, IReadOnlyDictionary<string, long> revisions, CancellationToken ct) => throw new NotSupportedException();
        public Task<SubscriptionPage> List(string cluster, SubscriptionFilter filter, CancellationToken ct) => throw new NotSupportedException();
    }
}
