using System.Collections.Concurrent;
using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Configuration;
using Orbit.Application.Naming;
using Orbit.Application.Streaming;
using Orbit.Domain.Auditing;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Application.Caching;

/// <summary>
/// 本集群最近读过的配置和实例列表。只响应声明可以接受 1 秒内内容的请求，其他请求仍然读取数据库。
/// 本节点的写入在返回成功之前就使旧内容失效，其他节点的写入由定时核对发现。
/// </summary>
public sealed class ReadCache
{
    /// <summary>距最近一次核对超过此时长就不再使用。SDK 依赖这个上限，收到通知后在 2 秒内要求最新内容。</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromSeconds(1);

    // 心跳和直接修改数据库不留审计，到期后重新读取。
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(10);
    // 没有人读取的内容不再保留，也不再为它核对数据库。
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    // 两次核对之间的变更过多时不再逐条读取，直接全部失效。
    private const long MaxChanges = 2000;
    // 每次核对的开销随命名空间的数量增加，超出后新的命名空间不使用内存。
    private const int MaxSpaces = 1000;

    private readonly IOrbitStore _store;
    private readonly string _cluster;
    private readonly CachePolicy _policy;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, CacheSpace> _spaces = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _trim = new();
    private volatile bool _paused;
    private long _sweptAt;
    private long _hits;
    private long _misses;

    /// <summary>功能关闭时不订阅变更，也不保留任何内容。</summary>
    public ReadCache(IOrbitStore store, Deployment server, CachePolicy policy, StreamSignal signals, TimeProvider? clock = null)
    {
        (_store, _cluster, _policy, _clock) = (store, server.ClusterId, policy, clock ?? TimeProvider.System);
        if (policy.Enabled) signals.Changed += Apply;
    }

    /// <summary>是否暂停使用内存，可以在运行中修改。暂停期间全部读取数据库，已有内容继续核对。</summary>
    public bool Paused
    {
        get => _paused;
        set => _paused = value;
    }

    /// <summary>由内存响应的读取次数。</summary>
    public long Hits => Interlocked.Read(ref _hits);

    /// <summary>可以使用内存，但仍需读取数据库的次数。</summary>
    public long Misses => Interlocked.Read(ref _misses);

    /// <summary>当前保留的项数和估算的内存占用。</summary>
    public (int Items, long Bytes) Measure() =>
        (_spaces.Values.Sum(space => space.Slots.Count(slot => slot.Entry is not null)), Bytes);

    private long Bytes => _spaces.Values.Sum(space => space.Bytes);

    /// <summary>查找配置的正式版。正在灰度的配置不在内存中，所有客户端得到的都是同一个版本。</summary>
    internal ConfigVersion? Config(string cluster, ConfigKey key) =>
        (ConfigVersion?)Find(cluster, key.NamespaceId, config: true, ConfigWriter.Target(key), key);

    /// <summary>查找服务的全部实例。有实例失联时不在内存中，列表内都是健康的实例。</summary>
    internal ServiceItem[]? Hosts(string cluster, ServiceKey key) =>
        (ServiceItem[]?)Find(cluster, key.NamespaceId, config: false, Registry.Target(key), key);

    private object? Find(string cluster, string ns, bool config, string target, object key)
    {
        if (!_policy.Enabled || _paused || cluster != _cluster) return null;
        var now = _clock.GetTimestamp();
        // 先取核对时刻再取内容。顺序相反时，可能把核对之前的旧内容当作刚核对过的。
        if (_spaces.TryGetValue(ns, out var space) && space.Checked is { } check &&
            _clock.GetElapsedTime(check.Stamp, now) <= Freshness && (_clock.GetUtcNow() - check.Time).Duration() <= Freshness &&
            (config ? space.Configs : space.Services).TryGetValue(target, out var slot) &&
            slot.Entry is { } entry && now < entry.Until && slot.Key.Equals(key))
        {
            slot.LastRead = space.LastRead = now;
            Interlocked.Increment(ref _hits);
            return entry.Content;
        }
        Interlocked.Increment(ref _misses);
        return null;
    }

    /// <summary>准备读取一个配置。返回空表示这次的结果不能保留。</summary>
    internal CacheTicket? Begin(string cluster, ConfigKey key) =>
        Begin(cluster, key.NamespaceId, config: true, ConfigWriter.Target(key), key);

    /// <summary>准备读取一个服务的实例。返回空表示这次的结果不能保留。</summary>
    internal CacheTicket? Begin(string cluster, ServiceKey key) =>
        Begin(cluster, key.NamespaceId, config: false, Registry.Target(key), key);

    private CacheTicket? Begin(string cluster, string ns, bool config, string target, object key)
    {
        if (!_policy.Enabled || _paused || cluster != _cluster) return null;
        var now = _clock.GetTimestamp();
        if (!_spaces.TryGetValue(ns, out var space))
        {
            if (_spaces.Count >= MaxSpaces) return null;
            space = _spaces.GetOrAdd(ns, static name => new(name));
            space.LastRead = now;
            Wake();
        }
        // 首次核对之前不知道变更位置，无法判断内容是否仍然有效。
        if (space.Checked is not { } check) return null;
        space.LastRead = now;
        var slot = (config ? space.Configs : space.Services).GetOrAdd(target, static (text, id) => new(text, id), key);
        if (!slot.Key.Equals(key)) return null;
        slot.LastRead = now;
        return new(space, slot, now, check.Mark.Id);
    }

    /// <summary>
    /// 保留一批读取的结果。须在读取内容的同一事务内调用，先确认这份数据不早于已经核对过的变更。
    /// 主备切换期间，连接池中可能还有通向旧主库的连接。
    /// </summary>
    internal static async Task Keep(IReadSession db, IReadOnlyCollection<(CacheTicket Ticket, Action Keep)> items)
    {
        if (items.Count == 0) return;
        var cursors = await db.ChangeCursors([.. items.Select(item => item.Ticket.Space.Name).Distinct()]);
        foreach (var (ticket, keep) in items)
            if (cursors.GetValueOrDefault(ticket.Space.Name) >= ticket.Cursor) keep();
    }

    /// <summary>保留刚读到的配置。</summary>
    internal void Keep(CacheTicket ticket, ConfigVersion version) =>
        Keep(ticket, version, Lifetime, 300 + 2L * version.Content.Length);

    /// <summary>保留刚读到的实例。validMs 之后可能有实例失联，须重新读取。</summary>
    internal void Keep(CacheTicket ticket, ServiceItem[] hosts, long validMs) =>
        Keep(ticket, hosts, validMs < Lifetime.TotalMilliseconds ? TimeSpan.FromMilliseconds(validMs) : Lifetime,
            hosts.Sum(item => 700 + 2L * item.Host.Metadata.Sum(pair => 30 + pair.Key.Length + pair.Value.Length)));

    private void Keep(CacheTicket ticket, object content, TimeSpan lifetime, long bytes)
    {
        // 单项过大时，为它腾出空间会挤掉大部分其他内容。
        if (bytes > _policy.MaxBytes / 4 || lifetime <= TimeSpan.Zero) return;
        var until = ticket.StartedAt + (long)(lifetime.TotalSeconds * _clock.TimestampFrequency);
        ticket.Space.Put(ticket.Slot, new(content, until, bytes), ticket.Version);
        if (Bytes > _policy.MaxBytes) Trim();
    }

    // 一次腾出两成，避免接近上限时每次读取都要整理。
    private void Trim()
    {
        if (!_trim.TryEnter()) return;
        try
        {
            var excess = Bytes - _policy.MaxBytes / 5 * 4;
            var held = _spaces.Values.SelectMany(space => space.Slots, (space, slot) => (space, slot, slot.Entry?.Bytes, slot.LastRead))
                .Where(item => item.Bytes is not null).OrderBy(item => item.LastRead).ToArray();
            foreach (var (space, slot, bytes, _) in held)
            {
                if (excess <= 0) break;
                space.Remove(slot);
                excess -= bytes!.Value;
            }
        }
        finally { _trim.Exit(); }
    }

    // 在写入返回成功之前调用。
    private void Apply(string cluster, IReadOnlyList<CommittedChange> changes)
    {
        if (cluster != _cluster) return;
        foreach (var change in changes)
            if (_spaces.TryGetValue(change.NamespaceId, out var space)) Apply(space, change);
    }

    private static void Apply(CacheSpace space, CommittedChange change)
    {
        // 删除命名空间时目标是空间名称，不能用来定位其中的内容。
        if (change.Action.StartsWith("namespace.", StringComparison.Ordinal)) space.InvalidateAll();
        else space.Invalidate(change.Target);
    }

    /// <summary>等到下一次核对的时刻。首次读取某个命名空间时提前返回，没有内容时一直等待。</summary>
    public Task WaitAsync(TimeSpan interval, CancellationToken ct) =>
        _wake.WaitAsync(_spaces.IsEmpty ? Timeout.InfiniteTimeSpan : interval, ct);

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>与数据库核对一次，使其他节点修改过的内容失效。不能并发调用。</summary>
    /// <exception cref="Exception">数据库不可用，已丢弃全部内容。</exception>
    public async Task CheckAsync(CancellationToken ct)
    {
        Sweep();
        CacheSpace[] spaces = [.. _spaces.Values];
        if (spaces.Length == 0) return;
        var (started, time) = (_clock.GetTimestamp(), _clock.GetUtcNow());
        try
        {
            var (latest, changes) = await _store.Read(_cluster, async db =>
            {
                var last = await db.LastChanges([.. spaces.Select(space => space.Name)]);
                var behind = spaces.Where(space => space.Checked is { } check && last.TryGetValue(space.Name, out var mark) &&
                    mark.Id > check.Mark.Id && mark.Id - check.Mark.Id <= MaxChanges).ToDictionary(space => space.Name, space => space.Checked!.Mark);
                return (last, behind.Count == 0 ? [] : await db.ChangesSince(behind));
            }, ct);
            foreach (var space in spaces)
            {
                var mark = latest.GetValueOrDefault(space.Name) ?? ChangeMark.None;
                if (space.Checked is { } check && (mark != check.Mark || IsSuspended(check, started, time)))
                {
                    // 没有取得变更的情况包括变更过多、位置变小，以及上次核对过的变更已经不存在，后两种说明数据库换成了另一份数据。
                    if (changes.GetValueOrDefault(space.Name) is { } found && !IsSuspended(check, started, time))
                        foreach (var change in found) Apply(space, change);
                    else space.InvalidateAll();
                }
                space.Checked = new(started, time, mark);
            }
        }
        catch (Exception)
        {
            // 故障期间可能切换到缺少最近提交的数据库，恢复后不能沿用之前的变更位置。
            _spaces.Clear();
            throw;
        }
    }

    // 挂起期间租约照常到期，而内容的使用期限按单调时钟计算，因此不能沿用。
    private bool IsSuspended(CacheCheck last, long stamp, DateTimeOffset time) =>
        (time - last.Time - _clock.GetElapsedTime(last.Stamp, stamp)).Duration() > Freshness;

    private void Sweep()
    {
        var now = _clock.GetTimestamp();
        if (_clock.GetElapsedTime(_sweptAt, now) < Lifetime) return;
        _sweptAt = now;
        foreach (var (name, space) in _spaces)
        {
            // 不存在的命名空间也会被读取，没有留下内容时尽快移除。
            if (_clock.GetElapsedTime(space.LastRead, now) >= (space.Slots.Any() ? Idle : Freshness)) _spaces.TryRemove(name, out _);
            else foreach (var slot in space.Slots.Where(slot => _clock.GetElapsedTime(slot.LastRead, now) >= Idle)) space.Remove(slot);
        }
    }
}
