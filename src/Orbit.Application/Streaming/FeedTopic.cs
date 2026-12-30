using Orbit.Domain.Naming;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>一个订阅目标的最新状态，以及下次需要重新读取它的条件。除快照外的字段由所属循环加锁访问。</summary>
internal sealed class FeedTopic(StreamTarget target)
{
    private (string, bool)[] _signature = [];
    private volatile StreamSnapshot? _current;

    internal StreamTarget Target { get; } = target;
    internal HashSet<StreamView> Views { get; } = [];

    /// <summary>最近一次读取所在的轮次，零表示尚未读取。</summary>
    internal long ReadRound { get; private set; }

    /// <summary>新订阅者要求至少在此轮次重新读取，避免向它交付订阅之前的旧状态。</summary>
    internal long RequestedRound { get; set; }

    internal StreamSnapshot Current => _current ?? throw new InvalidOperationException("订阅目标尚未读取。");

    private long _cursor;
    private long _dueAt;

    /// <summary>有新订阅者、命名空间有新提交，或到达租约边界时才需要重新读取。</summary>
    internal bool IsDue(long cursor, long now) => RequestedRound > ReadRound || cursor != _cursor || now >= _dueAt;

    /// <summary>保存新状态，返回订阅者能看到的内容是否变化。普通心跳只更新续约时间，不算变化。</summary>
    internal bool Update(StreamSnapshot snapshot, long cursor, long dueAt, long round)
    {
        (string, bool)[] signature = [.. snapshot.Hosts.Select(host => (host.StateTag, host.Healthy))];
        var changed = _current is not { } previous || previous.Revision != snapshot.Revision ||
            previous.Canary != snapshot.Canary || !signature.SequenceEqual(_signature);
        (_current, _signature, _cursor, _dueAt, ReadRound) = (snapshot, signature, cursor, dueAt, round);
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
