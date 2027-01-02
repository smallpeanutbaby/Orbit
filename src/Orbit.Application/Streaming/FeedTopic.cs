using Orbit.Domain.Common;
using Orbit.Domain.Naming;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>一个订阅目标的最新状态，以及下次需要重新读取它的条件。除快照外的字段由所属循环加锁访问。</summary>
internal sealed class FeedTopic(StreamTarget target)
{
    private volatile StreamSnapshot? _current;

    internal StreamTarget Target { get; } = target;

    /// <summary>订阅的是名称模式时有值。</summary>
    internal NamePattern? Pattern { get; } = target.IsPattern ? NamePattern.Parse(target.Name) : null;

    internal HashSet<StreamView> Views { get; } = [];

    /// <summary>最近一次读取所在的轮次，零表示尚未读取。</summary>
    internal long ReadRound { get; private set; }

    /// <summary>新订阅者要求至少在此轮次重新读取，避免向它交付订阅之前的旧状态。</summary>
    internal long RequestedRound { get; set; }

    /// <summary>有新订阅者在等待本轮读取。</summary>
    internal bool IsRequested => RequestedRound > ReadRound;

    /// <summary>按模式订阅时上一次读到的全部匹配项，尚未读取时为空集合。</summary>
    internal IReadOnlyDictionary<string, StreamSnapshot> Members => _current?.Members ?? new Dictionary<string, StreamSnapshot>();

    /// <summary>上一次读到的内容，尚未读取时为空。</summary>
    internal StreamSnapshot? Latest => _current;

    internal StreamSnapshot Current => _current ?? throw new InvalidOperationException("订阅目标尚未读取。");

    // 实例列表内容不变时，之后一秒内的新订阅者共用已经筛选、编码和压缩好的列表。
    private const int ReuseMs = 1000;
    private long _cursor;
    private long _dueAt;
    private long _checkAt;
    private long _readAt;

    /// <summary>没有新提交时发现的变化来自租约到期或定期核对，从应当读取的时刻算起。</summary>
    internal long DueSince(long now) => Math.Min(now, _dueAt);

    /// <summary>有新订阅者、命名空间有新提交，或到达租约边界时才需要重新读取。</summary>
    internal bool IsDue(long cursor, long now) => IsRequested || cursor != _cursor || now >= _dueAt;

    /// <summary>
    /// 按模式订阅时，如果只是其中一些服务到了租约边界，只需重新读取这些服务。返回它们的名称，需要读取全部时为空。
    /// 新服务出现必然有新提交，此时读取全部。
    /// </summary>
    internal string[]? Expiring(long cursor, long now) => IsRequested || cursor != _cursor || now >= _checkAt
        ? null : Members.Where(member => now >= member.Value.DueAt).Select(member => member.Key).ToArray();

    /// <summary>保存新状态，返回订阅者能看到的内容是否变化。</summary>
    /// <param name="snapshot">本轮读取的内容。</param>
    /// <param name="cursor">读取内容之前的变更位置。</param>
    /// <param name="now">数据库时间。</param>
    /// <param name="checkAt">下次完整核对的时刻。</param>
    /// <param name="round">本轮的编号。</param>
    internal bool Update(StreamSnapshot snapshot, long cursor, long now, long checkAt, long round)
    {
        var changed = _current is not { } previous || !snapshot.Matches(previous);
        if (changed || now - _readAt is < 0 or >= ReuseMs) (_current, _readAt) = (snapshot, now);
        if (!snapshot.IsPartial) _checkAt = checkAt;
        (_cursor, _dueAt, ReadRound) = (cursor, Math.Min(snapshot.DueAt, _checkAt), round);
        return changed;
    }

    /// <summary>
    /// 健康和过期状态随时间变化，心跳也不写审计，因此按租约推算下次读取时间。
    /// 失联实例随时可能续约恢复，在它恢复或过期前每轮都读取。
    /// </summary>
    internal static long NextCheck(IReadOnlyList<Instance> hosts, LeasePolicy lease, long now) =>
        hosts.Where(host => host.Ephemeral)
            .Select(host => host.Healthy ? host.LastBeat + lease.UnhealthyAfterMs : now)
            .DefaultIfEmpty(long.MaxValue).Min();
}
