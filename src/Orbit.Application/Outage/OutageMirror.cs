using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Identity;
using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.Domain.Identity;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Outage;

/// <summary>
/// 本集群的配置和账号在本节点内存中的副本，只在数据库不可用时用于读取配置。
/// 副本可能缺少刚发布的内容，查不到时一律按数据库不可用处理，不能报告为不存在或未授权。
/// </summary>
public sealed class OutageMirror(IOrbitStore store, IIdentityStore identities, Deployment server, OutagePolicy policy,
    TimeProvider? clock = null)
{
    // 数据库失去响应时，驱动默认要等 15 秒。副本能够回答的请求不必等这么久。
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);
    // 覆盖直接修改数据库等不留审计的变更。
    private static readonly TimeSpan FullCheck = TimeSpan.FromSeconds(30);
    // 单项正文可达 1 MiB，分批读取以免一次占用过多内存。
    private const int BatchSize = 20;
    // 账号变更的审计写在该命名空间。
    private const string AccountNamespace = "public";

    private sealed record Moment(DateTimeOffset Time, long Stamp);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<ConfigKey, ConfigCopy> _configs = [];
    private volatile IReadOnlyDictionary<string, Account> _accounts = new Dictionary<string, Account>();
    private Dictionary<string, long> _cursors = [];
    private long? _fullAt;
    private volatile Moment? _confirmed;
    private volatile bool _down;

    /// <summary>最近一次访问数据库失败，读取正由副本响应。</summary>
    public bool IsDown => _down;

    /// <summary>副本已建立，且距最后一次核对没有超过允许的时长。</summary>
    public bool IsAvailable => _confirmed is { } moment && _clock.GetElapsedTime(moment.Stamp) < policy.Limit;

    /// <summary>距最后一次核对的时长，尚未建立副本时为空。</summary>
    public TimeSpan? Age => _confirmed is { } moment ? _clock.GetElapsedTime(moment.Stamp) : null;

    /// <summary>副本中的配置数量，以及因内存上限没有保留正文的数量。</summary>
    public (int Held, int Omitted) Count()
    {
        lock (_gate)
        {
            var held = _configs.Values.Count(copy => copy.Stable is not null);
            return (held, _configs.Count - held);
        }
    }

    /// <summary>读取一项配置。database 须按同样的客户端选择版本，没有权限的请求不能调用。</summary>
    public async Task<OutageRead<ConfigVersion>> Config(UserScope scope, ConfigKey key, ConfigReader reader,
        Func<CancellationToken, Task<ConfigVersion>> database, CancellationToken ct)
    {
        // 副本只包含本集群，管理员跨集群读取时始终访问数据库。
        if (scope.ClusterId != server.ClusterId) return new(await database(ct), null);
        var result = await Read(async token => await database(token), () => Find(key)?.Choose(reader), ct);
        if (result.CapturedAt is null && Find(key) is { } copy) copy.LastRead = _clock.GetTimestamp();
        return new(result.Value!, result.CapturedAt);
    }

    /// <summary>按令牌摘要查找账号。摘要不存在且数据库正常时返回空。</summary>
    public async Task<Account?> Account(string digest, Func<CancellationToken, Task<Account?>> database, CancellationToken ct) =>
        (await Read(database, () => _accounts.GetValueOrDefault(digest), ct)).Value;

    private ConfigCopy? Find(ConfigKey key)
    {
        lock (_gate) return _configs.GetValueOrDefault(key);
    }

    private async Task<OutageRead<T?>> Read<T>(Func<CancellationToken, Task<T?>> database, Func<T?> copy, CancellationToken ct)
        where T : class
    {
        // 副本不能回答时与没有副本一样，由数据库访问决定结果和等待时间。
        if (!IsAvailable || !_down && copy() is null) return new(await database(ct), null);
        if (_down) return FromCopy(copy, null);
        try { return new(await Limited(database, ct), null); }
        catch (Exception error) when (!ct.IsCancellationRequested && IsOutage(error))
        {
            // 后续请求直接使用副本，由后台任务探测是否恢复。
            _down = true;
            return FromCopy(copy, error);
        }
    }

    private OutageRead<T?> FromCopy<T>(Func<T?> copy, Exception? cause) where T : class =>
        IsAvailable && copy() is { } value ? new(value, _confirmed!.Time) : throw new StorageUnavailableException(cause);

    private bool IsOutage(Exception error) => error is TimeoutException || store.IsUnavailable(error);

    private Task<T> Limited<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct) =>
        DatabaseCall.Run(read, Patience, _clock, default, ct);

    /// <summary>副本中一个配置的修订号和灰度，供数据库中断期间的新订阅使用。副本中没有时返回空，不能当作未发布。</summary>
    internal StreamSnapshot? Snapshot(ConfigKey key) => IsAvailable && Find(key) is { } copy ? copy.Snapshot() : null;

    /// <summary>副本中符合名称模式的全部配置。没有可用的副本时返回空。</summary>
    internal IReadOnlyDictionary<string, StreamSnapshot>? Snapshots(string ns, string group, NamePattern pattern)
    {
        if (!IsAvailable) return null;
        lock (_gate)
            return new SortedList<string, StreamSnapshot>(_configs.Values.Where(copy => copy.Key.NamespaceId == ns && copy.Key.Group == group &&
                pattern.Matches(copy.Key.Name)).ToDictionary(copy => copy.Key.Name, copy => copy.Snapshot()), StringComparer.Ordinal);
    }

    /// <summary>副本中各账号的版本，用来判断长连接的授权有没有变化。</summary>
    /// <exception cref="StorageUnavailableException">没有可用的副本。</exception>
    internal IReadOnlyDictionary<string, string> Versions(IReadOnlySet<string> usernames) => !IsAvailable ? throw new StorageUnavailableException()
        : _accounts.Values.Where(account => usernames.Contains(account.Username)).ToDictionary(account => account.Username, account => account.Version);

    /// <summary>与数据库核对一次，只重新读取有变更的命名空间。不能并发调用。</summary>
    /// <exception cref="Exception">数据库不可用或数据无法读取，已有的副本保持不变。</exception>
    public async Task RefreshAsync(CancellationToken ct)
    {
        try { await RefreshCore(ct); }
        catch (Exception error) when (!ct.IsCancellationRequested && IsOutage(error))
        {
            _down = true;
            throw;
        }
    }

    private async Task RefreshCore(CancellationToken ct)
    {
        var moment = new Moment(_clock.GetUtcNow(), _clock.GetTimestamp());
        // 先取变更位置再读内容，期间的提交会在下一轮再次读取，不会遗漏。
        var (spaces, cursors) = await Limited(token => store.Read(server.ClusterId, async db =>
        {
            var used = await db.ConfigNamespaces();
            return (used, await db.ChangeCursors([.. used.Append(AccountNamespace).Distinct()]));
        }, token), ct);
        _down = false;

        var full = _fullAt is not { } last || _clock.GetElapsedTime(last) >= FullCheck;
        bool Changed(string ns) => full || cursors.GetValueOrDefault(ns) != _cursors.GetValueOrDefault(ns);
        if (Changed(AccountNamespace)) _accounts = await identities.Credentials(server.ClusterId, ct);
        var changed = spaces.Where(Changed).ToArray();
        foreach (var ns in changed) await ReadNamespace(ns, ct);
        var known = spaces.ToHashSet(StringComparer.Ordinal);
        lock (_gate)
            foreach (var key in _configs.Keys.Where(key => !known.Contains(key.NamespaceId)).ToArray()) _configs.Remove(key);
        if (changed.Length > 0) await ReadContents(ct);

        // 全部读完才推进，中途失败时下一轮重新核对这些命名空间。
        _cursors = cursors;
        if (full) _fullAt = moment.Stamp;
        _confirmed = moment;
    }

    private async Task ReadNamespace(string ns, CancellationToken ct)
    {
        var (headers, releases) = await store.Read(server.ClusterId, async db =>
            (await db.ConfigMetadata(ns), await db.Releases.Active(ns)), ct);
        var canaries = releases.ToLookup(release => release.Change.Key);
        lock (_gate)
        {
            var live = new HashSet<ConfigKey>();
            foreach (var header in headers)
            {
                var key = new ConfigKey(ns, header.Group, header.Key);
                live.Add(key);
                if (!_configs.TryGetValue(key, out var copy)) _configs[key] = copy = new(key);
                copy.Revision = header.Revision;
                copy.SetCanaries([.. canaries[key]]);
            }
            foreach (var key in _configs.Keys.Where(key => key.NamespaceId == ns && !live.Contains(key)).ToArray()) _configs.Remove(key);
        }
    }

    // 旧正文在新正文读到之前继续保留，此时仍以上一次核对的时间对外说明。
    private async Task ReadContents(CancellationToken ct)
    {
        ConfigCopy[] order;
        lock (_gate) order = [.. _configs.Values.OrderByDescending(copy => copy.LastRead).ThenByDescending(copy => copy.Revision)];
        long used = 0;
        var pending = new List<ConfigCopy>(BatchSize);
        async Task Load()
        {
            var versions = await store.Read(server.ClusterId, db => db.Configs([.. pending.Select(copy => copy.Key)]), ct);
            var found = versions.ToDictionary(version => new ConfigKey(version.NamespaceId, version.Group, version.Key));
            foreach (var copy in pending)
                if (found.TryGetValue(copy.Key, out var version))
                {
                    copy.Stable = version;
                    copy.Revision = version.Revision;
                    used += copy.Bytes;
                }
            pending.Clear();
        }
        foreach (var copy in order)
        {
            if (used >= policy.CacheBytes) copy.Stable = null;
            else if (copy.IsCurrent) used += copy.Bytes;
            else
            {
                pending.Add(copy);
                if (pending.Count == BatchSize) await Load();
            }
        }
        if (pending.Count > 0) await Load();
    }
}
