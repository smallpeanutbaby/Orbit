using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Identity;
using Orbit.Application.Outage;
using Orbit.Domain.Configuration;
using Orbit.Domain.Identity;
using Orbit.Domain.Naming;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Outage;

/// <summary>检查副本的有效期、内存上限和各种查不到的情况。网络中断由 tests/outage.py 在真实数据库上验证。</summary>
public sealed class OutageMirrorTests
{
    private static readonly ConfigKey Key = new("prod", "shop", "color");
    private static readonly UserScope Scope = new("alpha", "web");
    private readonly FeedStore _store = new();
    private readonly Accounts _accounts = new();
    private readonly ManualClock _clock = new();

    private OutageMirror Mirror(long bytes = 1 << 20) => new(_store, _accounts,
        new("alpha", "a", "http://a", "1", "PostgreSQL", false, new LeasePolicy(15_000, 30_000), 2000, 10_000),
        new(TimeSpan.FromMinutes(30), bytes), _clock);

    private void Publish(ConfigKey key, string content, long revision) => _store.Change(data =>
    {
        data.Versions[key] = new(key.NamespaceId, key.Group, key.Name, "text", content, revision, revision);
        _ = data.Audit(key.NamespaceId, "config.publish", key.Name, "alice");
    });

    private Task<OutageRead<ConfigVersion>> Read(OutageMirror mirror, ConfigKey key, string cluster = "alpha") =>
        mirror.Config(Scope with { ClusterId = cluster }, key, ConfigReader.Anonymous, ct => _store.Read(cluster,
            async db => await db.Config(key) ?? throw new KeyNotFoundException(), ct), default);

    /// <summary>正常时始终读数据库。中断后返回副本和核对时间，超过期限后不再使用。</summary>
    [Fact]
    public async Task CopyIsUsedOnlyDuringAnOutageAndExpires()
    {
        Publish(Key, "blue", 1);
        var mirror = Mirror();
        await mirror.RefreshAsync(default);
        var confirmed = _clock.GetUtcNow();
        Publish(Key, "green", 2);
        Assert.Equal(("green", null), ((await Read(mirror, Key)).Value.Content, (await Read(mirror, Key)).CapturedAt));

        _store.Down = true;
        _clock.Advance(TimeSpan.FromMinutes(1));
        var copy = await Read(mirror, Key);
        Assert.Equal(("blue", confirmed), (copy.Value.Content, copy.CapturedAt));
        Assert.True(mirror.IsDown);
        await Assert.ThrowsAsync<IOException>(() => mirror.RefreshAsync(default));
        _clock.Advance(TimeSpan.FromMinutes(29));
        Assert.False(mirror.IsAvailable);
        await Assert.ThrowsAsync<IOException>(() => Read(mirror, Key));

        _store.Down = false;
        await mirror.RefreshAsync(default);
        Assert.False(mirror.IsDown);
        Assert.Equal(("green", null), ((await Read(mirror, Key)).Value.Content, (await Read(mirror, Key)).CapturedAt));
    }

    /// <summary>中断期间仍按优先级选择灰度候选，未命中的客户端读取正式版。</summary>
    [Fact]
    public async Task CopyKeepsEveryCanaryCandidate()
    {
        Publish(Key, "blue", 1);
        var stable = await _store.Read("alpha", db => db.Config(Key), default);
        foreach (var (content, label, priority) in new[] { ("green", "hz", 50), ("gold", "test", 90) })
        {
            var targets = CanaryTargets.Create(null, new Dictionary<string, string?[]?> { ["group"] = [label, "both"] });
            var release = ConfigRelease.Submit(new(Key, "text", content, 1), stable, null, "alice", 1, targets, priority);
            _store.Change(data => _ = data.ReleaseCommands.Add(release.Decide("approve", "bob", 2)));
        }
        var mirror = Mirror();
        await mirror.RefreshAsync(default);
        _store.Down = true;
        foreach (var (label, content) in new[] { ("hz", "green"), ("test", "gold"), ("both", "gold"), ("other", "blue") })
        {
            var reader = new ConfigReader(null, null, ClientLabels.Parse($"group={label}"));
            var copy = await mirror.Config(Scope, Key, reader, ct => _store.Read("alpha", async db => (await db.Config(Key))!, ct), default);
            Assert.Equal(content, copy.Value.Content);
        }
    }

    /// <summary>副本中没有的键和令牌报告为数据库不可用。跨集群读取不使用副本。</summary>
    [Fact]
    public async Task MissingEntriesAreReportedAsUnavailable()
    {
        Publish(Key, "blue", 1);
        var account = Account.Create("web", "service", [new("prod", "shop", "config", "*", "read")]);
        _accounts.Items["known"] = account;
        var mirror = Mirror();
        await mirror.RefreshAsync(default);
        _store.Down = true;
        await Read(mirror, Key);
        await Assert.ThrowsAsync<StorageUnavailableException>(() => Read(mirror, Key with { Name = "other" }));
        await Assert.ThrowsAsync<IOException>(() => Read(mirror, Key, "beta"));
        Task<Account?> Database(CancellationToken ct) => throw new IOException();
        Assert.Same(account, await mirror.Account("known", Database, default));
        await Assert.ThrowsAsync<StorageUnavailableException>(() => mirror.Account("unknown", Database, default));
    }

    /// <summary>数据库不响应时只等待几秒，业务错误则原样返回，不会触发副本。</summary>
    [Fact]
    public async Task HangsAreCutShortAndBusinessErrorsPassThrough()
    {
        Publish(Key, "blue", 1);
        var mirror = Mirror();
        await mirror.RefreshAsync(default);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => mirror.Config(Scope, Key, ConfigReader.Anonymous,
            _ => throw new KeyNotFoundException(), default));
        Assert.False(mirror.IsDown);
        var hung = mirror.Config(Scope, Key, ConfigReader.Anonymous,
            _ => new TaskCompletionSource<ConfigVersion>().Task, default);
        Assert.False(hung.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal("blue", (await hung).Value.Content);
    }

    /// <summary>取消查询本身也可能卡住，例如驱动要另建连接通知数据库。到时限后仍须立即返回副本。</summary>
    [Fact]
    public async Task BlockedCancellationDoesNotDelayTheCopy()
    {
        Publish(Key, "blue", 1);
        var mirror = Mirror();
        await mirror.RefreshAsync(default);
        using var release = new ManualResetEventSlim();
        var pending = new TaskCompletionSource<ConfigVersion>();
        var read = mirror.Config(Scope, Key, ConfigReader.Anonymous, ct =>
        {
            ct.Register(() => release.Wait(TimeSpan.FromSeconds(30)));
            return pending.Task;
        }, default);
        _clock.Advance(TimeSpan.FromSeconds(4));
        try { Assert.Equal("blue", (await read.WaitAsync(TimeSpan.FromSeconds(10))).Value.Content); }
        finally { release.Set(); pending.SetCanceled(); }
    }

    /// <summary>没有变更的命名空间不重新读取。删除的配置移出副本，未留下审计的修改在定期核对时补上。</summary>
    [Fact]
    public async Task RefreshReadsOnlyWhatChanged()
    {
        Publish(Key, "blue", 1);
        Publish(new("dev", "shop", "size"), "10", 2);
        var mirror = Mirror();
        await mirror.RefreshAsync(default);
        var before = _store.Reads;
        await mirror.RefreshAsync(default);
        Assert.Equal(before + 1, _store.Reads);

        _store.Change(data => data.Versions.Remove(new("dev", "shop", "size")));
        await mirror.RefreshAsync(default);
        Assert.Equal((1, 0), mirror.Count());

        _store.Change(data => data.Versions[Key] = data.Versions[Key] with { Content = "green", Revision = 3 });
        _clock.Advance(TimeSpan.FromSeconds(30));
        await mirror.RefreshAsync(default);
        _store.Down = true;
        Assert.Equal("green", (await Read(mirror, Key)).Value.Content);
    }

    /// <summary>超出内存上限时保留最近读取过的配置。</summary>
    [Fact]
    public async Task RecentlyReadConfigsAreKeptWithinTheLimit()
    {
        var keys = Enumerable.Range(1, 60).Select(i => Key with { Name = "k" + i }).ToArray();
        foreach (var (key, i) in keys.Select((key, i) => (key, i))) Publish(key, new string('x', 1000), i + 1);
        var mirror = Mirror(30 * 2256);
        await mirror.RefreshAsync(default);
        Assert.Equal(60, mirror.Count().Held + mirror.Count().Omitted);
        Assert.InRange(mirror.Count().Held, 30, 40);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await Read(mirror, keys[0]);
        Publish(keys[59], "changed", 100);
        await mirror.RefreshAsync(default);
        _store.Down = true;
        Assert.Equal(1000, (await Read(mirror, keys[0])).Value.Content.Length);
        await Assert.ThrowsAsync<StorageUnavailableException>(() => Read(mirror, keys[1]));
    }

    private sealed class Accounts : IIdentityStore
    {
        internal Dictionary<string, Account> Items { get; } = [];

        public Task<IReadOnlyDictionary<string, Account>> Credentials(string cluster, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, Account>>(Items.ToDictionary());

        public Task<IReadOnlyList<Account>> List(string cluster, CancellationToken ct) => throw new NotSupportedException();
        public Task<Account?> Find(string cluster, string username, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, Account>> Resolve(string cluster, IReadOnlyCollection<string> digests, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string>> Versions(string cluster, IReadOnlyCollection<string> usernames, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<Account> Save(UserScope scope, Account account, string? expectedVersion, string? digest, string action, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<Role>> Roles(string cluster, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveRole(UserScope scope, Role role, string? expectedVersion, CancellationToken ct) => throw new NotSupportedException();
        public Task DropRole(UserScope scope, string name, string expectedVersion, CancellationToken ct) => throw new NotSupportedException();
    }
}
