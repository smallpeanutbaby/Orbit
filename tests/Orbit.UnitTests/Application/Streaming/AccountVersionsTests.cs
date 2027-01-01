using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Identity;
using Orbit.Application.Streaming;
using Orbit.Domain.Identity;
using Orbit.Domain.Naming;

namespace Orbit.UnitTests.Application.Streaming;

/// <summary>验证推送前的账号核对会合并查询，且不使用调用之前开始的查询结果。</summary>
public sealed class AccountVersionsTests
{
    private readonly Storage _storage = new();
    private readonly AccountVersions _versions;

    public AccountVersionsTests() => _versions = new(_storage, new Deployment("alpha", "node-1", "http://node-1",
        "0.0.0", "SQLite", false, new LeasePolicy(15_000, 30_000), 1000, 3000));

    /// <summary>查询期间到达的连接都等待下一次查询，能看到刚刚提交的撤销。</summary>
    [Fact]
    public async Task CombinesWaitingConnectionsIntoTheNextQuery()
    {
        var first = _versions.ReadAsync("robot-0", default);
        await _storage.Started.WaitAsync(TimeSpan.FromSeconds(5));
        var waiting = Enumerable.Range(0, 200).Select(i => _versions.ReadAsync($"robot-{i % 3}", default)).ToArray();
        _storage.Version = "new";
        _storage.Release.Release(2);

        Assert.Equal("old", await first);
        Assert.All(await Task.WhenAll(waiting), version => Assert.Equal("new", version));
        Assert.Equal(2, _storage.Lookups.Count);
        Assert.Equal(["robot-0", "robot-1", "robot-2"], _storage.Lookups[1].Order());
    }

    /// <summary>短暂故障自动重试，持续故障交给调用方断开连接。取消一次等待不影响后续查询。</summary>
    [Fact]
    public async Task ReportsLastingFailuresAndRecovers()
    {
        using var cancel = new CancellationTokenSource();
        var abandoned = _versions.ReadAsync("robot", cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        _storage.Release.Release(100);
        _storage.Failures = 1;
        Assert.Equal("old", await _versions.ReadAsync("robot", default));
        Assert.Null(await _versions.ReadAsync("missing", default));
        _storage.Failures = int.MaxValue;
        await Assert.ThrowsAsync<IOException>(() => _versions.ReadAsync("robot", default));
        _storage.Failures = 0;
        Assert.Equal("old", await _versions.ReadAsync("robot", default));
    }

    private sealed class Storage : IIdentityStore
    {
        internal readonly SemaphoreSlim Started = new(0);
        internal readonly SemaphoreSlim Release = new(0);
        internal readonly List<string[]> Lookups = [];
        internal volatile string Version = "old";
        internal int Failures;

        public async Task<IReadOnlyDictionary<string, string>> Versions(string cluster, IReadOnlyCollection<string> usernames, CancellationToken ct)
        {
            Assert.Equal("alpha", cluster);
            var version = Version;
            Lookups.Add([.. usernames]);
            Started.Release();
            await Release.WaitAsync(ct);
            if (Failures > 0 && Failures-- > 0) throw new IOException("数据库不可用");
            return usernames.Where(name => name != "missing").ToDictionary(name => name, _ => version);
        }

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
