using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Identity;
using Orbit.Application.Streaming;
using Orbit.Domain.Identity;
using Orbit.Domain.Naming;
using Orbit.Domain.Streaming;

namespace Orbit.UnitTests.Application.Streaming;

/// <summary>验证同时到期的心跳合并为一次查询，并把各连接的结果正确分发。</summary>
public sealed class ConnectionChecksTests
{
    private readonly Storage _storage = new();
    private readonly ConnectionChecks _checks;

    public ConnectionChecksTests() => _checks = new(_storage, _storage, new Deployment("alpha", "node-1", "http://node-1",
        "0.0.0", "SQLite", false, new LeasePolicy(15_000, 30_000), 1000, 3000));

    [Fact]
    public async Task CombinesConcurrentChecks()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(i =>
            _checks.CheckAsync(Lease(i == 7 ? "lost" : $"lease-{i}"), i % 4 == 0 ? null : $"robot-{i % 4}", default)));

        Assert.Equal(200, Assert.Single(_storage.Renewals));
        Assert.Equal(new[] { "robot-1", "robot-2", "robot-3" }, Assert.Single(_storage.Lookups).Order());
        Assert.Equal(7, Assert.Single(Enumerable.Range(0, 200), i => !results[i].Alive));
        Assert.Null(results[0].AccountVersion);
        Assert.Equal("version-of-robot-1", results[1].AccountVersion);
        // 账号已不存在时返回空，由连接重新完整核对。
        Assert.Null(results[3].AccountVersion);
    }

    /// <summary>短暂故障自动重试，不断开同批连接。持续故障时本批失败，之后的心跳重新查询。</summary>
    [Fact]
    public async Task RetriesBriefFailuresAndReportsLongOnes()
    {
        _storage.Failures = 1;
        Assert.True((await _checks.CheckAsync(Lease("a"), null, default)).Alive);

        _storage.Failures = int.MaxValue;
        await Assert.ThrowsAsync<IOException>(() => _checks.CheckAsync(Lease("a"), null, default));

        _storage.Failures = 0;
        Assert.True((await _checks.CheckAsync(Lease("a"), null, default)).Alive);
        Assert.Empty(_storage.Lookups);
    }

    /// <summary>中断期间没有登记成功的连接不断开，恢复后重新登记。</summary>
    [Fact]
    public async Task RegistersLeasesMissedDuringAnOutage()
    {
        Assert.True((await _checks.CheckAsync(Lease("lost", saved: false), null, default)).Alive);
        Assert.Equal(["lost"], _storage.Registered);
    }

    /// <summary>通知过新修订号的连接随下一次续约写入目录，写入失败时保留到下次，没有变化时不重复写入。</summary>
    [Fact]
    public async Task SavesOnlyChangedRevisions()
    {
        var (first, second) = (Lease("a"), Lease("b"));
        Task Check() => Task.WhenAll(_checks.CheckAsync(first, null, default), _checks.CheckAsync(second, null, default));
        first.Notified(12);
        await Check();
        await Check();
        second.Notified(0);
        first.Notified(13);
        _storage.Failures = int.MaxValue;
        await Assert.ThrowsAsync<IOException>(Check);
        _storage.Failures = 0;
        await Check();
        Assert.Equal(["a=12", "", "a=13,b=0"], _storage.Revisions);
    }

    private static StreamLease Lease(string id, bool saved = true)
    {
        var lease = new StreamLease(id, new UserScope("alpha", "reader"), "node-1", "sse",
            new StreamClient(null, null), [StreamTarget.Service(new("dev", "shop", "orders"))]);
        if (saved) lease.Saved();
        return lease;
    }

    // 只实现心跳用到的两个查询，其他调用都视为错误。
    private sealed class Storage : IStreamStore, IIdentityStore
    {
        internal readonly List<int> Renewals = [];
        internal readonly List<string> Revisions = [];
        internal readonly List<string[]> Lookups = [];
        internal readonly List<string> Registered = [];
        internal int Failures;

        public Task<IReadOnlySet<string>> Renew(IReadOnlyCollection<string> leases, IReadOnlyDictionary<string, long> revisions, CancellationToken ct)
        {
            if (Failures > 0 && Failures-- > 0) throw new IOException("数据库不可用");
            Renewals.Add(leases.Count);
            Revisions.Add(string.Join(',', revisions.OrderBy(item => item.Key).Select(item => $"{item.Key}={item.Value}")));
            return Task.FromResult<IReadOnlySet<string>>(leases.Where(id => id != "lost").ToHashSet());
        }

        public Task<IReadOnlyDictionary<string, string>> Versions(string cluster, IReadOnlyCollection<string> usernames, CancellationToken ct)
        {
            Assert.Equal("alpha", cluster);
            Lookups.Add([.. usernames]);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(
                usernames.Where(name => name != "robot-3").ToDictionary(name => name, name => "version-of-" + name));
        }

        public Task Register(IReadOnlyCollection<StreamLease> leases, CancellationToken ct)
        {
            Registered.AddRange(leases.Select(lease => lease.Id));
            return Task.CompletedTask;
        }

        public Task Remove(IReadOnlyCollection<StreamLease> leases, CancellationToken ct) => throw new NotSupportedException();
        public Task<SubscriptionPage> List(string cluster, SubscriptionFilter filter, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, Account>> Credentials(string cluster, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Account>> List(string cluster, CancellationToken ct) => throw new NotSupportedException();
        public Task<Account?> Find(string cluster, string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, Account>> Resolve(string cluster, IReadOnlyCollection<string> digests, CancellationToken ct) => throw new NotSupportedException();
        public Task<Account> Save(UserScope scope, Account account, string? expectedVersion, string? digest, string action, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<Role>> Roles(string cluster, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveRole(UserScope scope, Role role, string? expectedVersion, CancellationToken ct) => throw new NotSupportedException();
        public Task DropRole(UserScope scope, string name, string expectedVersion, CancellationToken ct) => throw new NotSupportedException();
    }
}
