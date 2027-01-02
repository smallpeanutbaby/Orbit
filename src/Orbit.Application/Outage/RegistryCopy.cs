using Orbit.Domain.Auditing;
using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>本集群全部服务实例在内存中的登记。数据库正常时随变更更新，中断时直接读写。由调用方加锁访问。</summary>
internal sealed class RegistryCopy(LeasePolicy lease, TimeProvider clock)
{
    // 中断前最后几秒的变更可能还没有传到其他节点，也可能在主备切换时丢失，需要互相补齐。
    private static readonly TimeSpan RecentTime = TimeSpan.FromSeconds(10);
    private const int FullCheckSeconds = 60;
    private readonly Dictionary<string, RegistrySpace> _spaces = new(StringComparer.Ordinal);
    private readonly List<(InstanceKey Key, CommittedChange Change)> _recent = [];
    private HashSet<InstanceKey> _silent = [];
    private long _time;
    private long? _stamp;
    private long _latest;

    internal LeasePolicy Lease => lease;

    /// <summary>用最近一次读到的数据库时间推算的当前时间，不受本机系统时间影响。</summary>
    internal long Now => _time + (long)(Age ?? TimeSpan.Zero).TotalMilliseconds;

    /// <summary>距最近一次与数据库核对的时长，还没有核对过时为空。</summary>
    internal TimeSpan? Age => _stamp is { } stamp ? clock.GetElapsedTime(stamp) : null;

    /// <summary>从此刻起计算实例的失联时间。还不能确认收到了全部心跳时为最大值，实例不会失联。</summary>
    internal long CountFrom { get; set; } = long.MaxValue;

    /// <summary>此刻之前的心跳已经收齐，使用单调时钟。之后的时间不计入失联时间，为空时只有本节点接收心跳。</summary>
    internal long? HeardAt { get; set; }

    // 心跳截止到何时，超过后不能断定实例已经失联。
    private long Waiting => HeardAt is { } heard ? (long)clock.GetElapsedTime(heard).TotalMilliseconds : 0;

    internal IReadOnlyDictionary<string, RegistrySpace> Spaces => _spaces;

    internal int Count => _spaces.Values.Sum(space => space.Services.Values.Sum(service => service.Count));

    internal HeldInstance? Find(InstanceKey key) => _spaces.GetValueOrDefault(key.Service.NamespaceId)?.Find(key);

    internal InstanceOverride? Cover(InstanceKey key) =>
        _spaces.GetValueOrDefault(key.Service.NamespaceId)?.Covers.GetValueOrDefault(key);

    /// <summary>返回可以按租约判断的实例。</summary>
    internal Instance View(HeldInstance held) => held.View(Now, CountFrom, Waiting);

    /// <summary>返回命名空间，不存在时新建。</summary>
    internal RegistrySpace Space(string ns)
    {
        if (!_spaces.TryGetValue(ns, out var space)) _spaces[ns] = space = new();
        return space;
    }

    /// <summary>
    /// 各命名空间上次核对的位置。没有见过的空间从全部空间的最大编号开始，它之前的变更不会是最近几秒的。
    /// 首次核对时没有参照，返回空值。
    /// </summary>
    internal Func<string, ChangeMark?> Marks()
    {
        var marks = _spaces.ToDictionary(space => space.Key, space => space.Value.Mark, StringComparer.Ordinal);
        ChangeMark? latest = _stamp is null ? null : new(_latest, 0);
        return ns => marks.GetValueOrDefault(ns) ?? latest;
    }

    /// <summary>根据变更位置决定需要读取的服务。对应空值时读取整个命名空间，没有变化的命名空间不出现在结果中。</summary>
    internal Dictionary<string, HashSet<(string Group, string Service)>?> Plan(RegistryHead head)
    {
        var plan = new Dictionary<string, HashSet<(string, string)>?>(StringComparer.Ordinal);
        var now = clock.GetTimestamp();
        foreach (var ns in head.Spaces)
        {
            var mark = head.Marks.GetValueOrDefault(ns) ?? ChangeMark.None;
            if (!_spaces.TryGetValue(ns, out var space) || now >= space.FullAt) plan[ns] = null;
            else if (mark != space.Mark)
            {
                var services = head.Changes.GetValueOrDefault(ns) is { } changes ? Affected(changes) : null;
                if (services is not { Count: 0 }) plan[ns] = services;
            }
        }
        // 不再失联的实例可能恢复了心跳，也可能已经过期移除，后者不留审计。
        foreach (var key in _silent.Where(key => !head.Silent.ContainsKey(key) && Find(key) is not null))
        {
            var ns = key.Service.NamespaceId;
            if (!plan.TryGetValue(ns, out var services)) plan[ns] = services = [];
            services?.Add((key.Service.GroupName, key.Service.ServiceName));
        }
        return plan;
    }

    // 名称中含有斜杠时无法准确拆分，返回空以读取整个命名空间。
    private static HashSet<(string, string)>? Affected(List<CommittedChange> changes)
    {
        var services = new HashSet<(string, string)>();
        foreach (var change in changes)
        {
            if (change.Action.StartsWith("namespace.", StringComparison.Ordinal)) return null;
            var instance = change.Action.StartsWith("instance.", StringComparison.Ordinal);
            if (!instance && !change.Action.StartsWith("service.", StringComparison.Ordinal)) continue;
            var parts = change.Target.Split('/');
            if (parts.Length != (instance ? 4 : 2)) return null;
            services.Add((parts[0], parts[1]));
        }
        return services;
    }

    /// <summary>保存一次核对的结果。</summary>
    /// <param name="head">先读到的变更位置。</param>
    /// <param name="contents">随后读到的内容。</param>
    /// <param name="stamp">开始读取的时刻，使用单调时钟。</param>
    internal void Apply(RegistryHead head, IEnumerable<RegistryContent> contents, long stamp)
    {
        foreach (var content in contents)
        {
            var space = Space(content.NamespaceId);
            if (content.Services is null)
            {
                space.Replace(content.Hosts);
                space.FullAt = clock.GetTimestamp() +
                    (long)(FullCheckSeconds * (0.75 + Random.Shared.NextDouble() / 2) * clock.TimestampFrequency);
            }
            else space.Replace(content.Services, content.Hosts);
            space.Replace(content.Covers, content.Settings);
        }
        var known = head.Spaces.ToHashSet(StringComparer.Ordinal);
        foreach (var ns in _spaces.Keys.Where(ns => !known.Contains(ns)).ToArray()) _spaces.Remove(ns);
        foreach (var (ns, space) in _spaces) space.Mark = head.Marks.GetValueOrDefault(ns) ?? ChangeMark.None;
        foreach (var key in _silent)
            if (Find(key) is { } held) held.Silent = false;
        foreach (var (key, beat) in head.Silent)
            if (Find(key) is { } held) (held.Silent, held.BeatAt) = (true, beat);
        _silent = [.. head.Silent.Keys];
        (_time, _stamp, _latest) = (head.Now, stamp, head.Marks.Values.Select(mark => mark.Id).Append(0).Max());

        _recent.RemoveAll(item => head.Now - item.Change.Time > RecentTime.TotalMilliseconds);
        foreach (var change in head.Changes.Values.OfType<List<CommittedChange>>().SelectMany(changes => changes))
            if (change.Action is "instance.register" or "instance.update" or "instance.delete" or "instance.disconnect" &&
                head.Now - change.Time <= RecentTime.TotalMilliseconds && Parse(change) is { } key) _recent.Add((key, change));
    }

    private static InstanceKey? Parse(CommittedChange change)
    {
        var parts = change.Target.Split('/');
        if (parts.Length != 4) return null;
        var colon = parts[3].LastIndexOf(':');
        return colon > 0 && int.TryParse(parts[3].AsSpan(colon + 1), out var port)
            ? new(new(change.NamespaceId, parts[0], parts[1]), parts[2], parts[3][..colon], port) : null;
    }

    /// <summary>开始直接读写内存。返回中断前最后几秒的变更，用来补齐其他节点。</summary>
    internal List<RegistryChange> Freeze()
    {
        (CountFrom, HeardAt) = (long.MaxValue, null);
        // 订阅可能保留着上次中断期间的变更位置，不能与它相同。
        foreach (var space in _spaces.Values) space.Cursor--;
        var changes = _recent.GroupBy(item => item.Key).Select(group => group.MaxBy(item => item.Change.Time))
            .Where(item => Find(item.Key)?.Host.Ephemeral != false)
            .Select(item => Describe(item.Key, item.Change.Action, item.Change.Actor, item.Change.Time, "")).ToList();
        _recent.Clear();
        return changes;
    }

    /// <summary>恢复访问数据库之后，要求重新读取全部内容。</summary>
    internal void Expire()
    {
        foreach (var space in _spaces.Values) space.FullAt = 0;
    }

    /// <summary>用实例目前的状态描述一次变更。</summary>
    internal RegistryChange Describe(InstanceKey key, string action, string actor, long time, string nodeId)
    {
        if (Find(key) is not { } held) return new(key, null, false, 0, action, actor, time, nodeId);
        var own = Cover(key)?.Reveal(held.Host) ?? held.Host;
        return new(key, OwnSettings.Of(own), own.Healthy, View(held).LastBeat, action, actor, time, nodeId);
    }

    /// <summary>保存其他节点发来的变更。</summary>
    internal void Accept(RegistryChange change)
    {
        var space = Space(change.Key.Service.NamespaceId);
        if (change.Own is { } own)
        {
            var host = change.Instance(own, change.BeatAt);
            if (space.Covers.GetValueOrDefault(change.Key) is { } cover)
            {
                space.Covers[change.Key] = cover with { Own = own };
                host = cover.Cover(host);
            }
            space.Put(new(host));
        }
        else space.Remove(change.Key);
        space.Cursor--;
    }

    /// <summary>记录一次心跳，实例随之恢复健康。</summary>
    internal void Beat(InstanceKey key, long time)
    {
        if (Find(key) is not { } held || !held.Host.Ephemeral) return;
        held.BeatAt = Math.Max(held.BeatAt, Math.Min(time, Now));
        held.Silent = false;
        if (!held.Host.Healthy) held.Host = held.Host with { Healthy = true };
    }

    /// <summary>移除租约已经到期的临时实例，返回它们的地址。</summary>
    internal List<InstanceKey> RemoveExpired()
    {
        var (now, waiting, expired) = (Now, Waiting, new List<InstanceKey>());
        foreach (var space in _spaces.Values)
        {
            InstanceKey[] gone = [.. space.Hosts.Where(held => held.View(now, CountFrom, waiting).At(now, lease) is null).Select(held => held.Host.Identity())];
            if (gone.Length == 0) continue;
            foreach (var key in gone) space.Remove(key);
            space.Cursor--;
            expired.AddRange(gone);
        }
        return expired;
    }
}
