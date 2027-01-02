using Orbit.Domain.Clusters;
using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>
/// 数据库中断前在线的其他节点。根据能否联系上它们，判断本节点可以代替数据库，还是只有自己断开了。由调用方加锁访问。
/// </summary>
internal sealed class PeerGroup(string nodeId, Func<Peer, Task<bool>> exchange, TimeProvider clock)
{
    // 本节点的登记比其他节点旧得多，说明它很早就与数据库断开，不能再用旧内容回答。
    private static readonly TimeSpan MaxLag = TimeSpan.FromSeconds(10);
    // 中断期间每个节点约每秒发送一次。只能发出而收不到消息的节点不能回答，它的登记会逐渐过时。
    private static readonly TimeSpan MaxSilence = TimeSpan.FromSeconds(6);
    // 节点断电时，要等发送超时才能确认大家都联系不上它。正在回答的节点多等一会儿，避免全部节点同时停止。
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(12);
    private readonly Dictionary<string, Peer> _peers = new(StringComparer.Ordinal);
    private bool _blocked;

    /// <summary>本次启动的标识，加入集群后才有。</summary>
    internal string? SessionId { get; set; }

    /// <summary>本节点的成员记录，还没有加入集群时为空。</summary>
    internal Member? Self { get; private set; }

    internal IReadOnlyCollection<Peer> All => _peers.Values;

    /// <summary>
    /// 可以确认收到了集群的全部心跳。联系不上的节点如果也没有其他节点能联系上，就不可能代替数据库接收心跳，不必等待它。
    /// </summary>
    internal bool Complete
    {
        get
        {
            var reached = Reached;
            return _peers.Values.All(peer => IsMutual(peer) || !peer.Connected && !reached.Contains(peer.Node.NodeId));
        }
    }

    // 联系得上的节点各自又能联系上哪些节点。
    private HashSet<string> Reached =>
        _peers.Values.Where(peer => peer.Connected).SelectMany(peer => peer.Contacts).ToHashSet(StringComparer.Ordinal);

    /// <summary>双方都能收到对方的消息。</summary>
    internal bool IsMutual(Peer peer) => peer.Connected && Heard(peer, MaxSilence);

    private bool Heard(Peer peer, TimeSpan within) => peer.HeardAt is { } heard && clock.GetElapsedTime(heard) < within;

    /// <summary>各节点最近一次消息中最早的时刻，此后的心跳可能还没有收齐。没有其他节点时为空。</summary>
    internal long? HeardAt => _peers.Values.Where(IsMutual).Min(peer => peer.HeardAt);

    /// <summary>最近一次联系成功的节点。</summary>
    internal string[] Contacts => [.. _peers.Values.Where(peer => peer.Connected).Select(peer => peer.Node.NodeId)];

    internal Peer? Find(string node) => _peers.GetValueOrDefault(node);

    /// <summary>更新在线节点。同名节点重新启动后视为新的节点。</summary>
    /// <param name="nodes">数据库中的全部节点。</param>
    /// <param name="now">读取时的数据库时间。</param>
    /// <param name="settled">数据库已经持续可用一段时间。刚恢复时其他节点还没有来得及续约，不能当作离线。</param>
    internal void Update(IReadOnlyCollection<Member> nodes, long now, bool settled)
    {
        var known = nodes.ToDictionary(node => node.NodeId, StringComparer.Ordinal);
        // 崩溃后重新启动时，数据库中还保留着上次启动的记录，不能当作本节点。
        Self = known.GetValueOrDefault(nodeId) is { } self && self.SessionId == SessionId ? self : null;
        foreach (var peer in _peers.Values.ToArray())
            if (known.GetValueOrDefault(peer.Node.NodeId) is not { LastSeen: > 0 } node || node.SessionId != peer.Node.SessionId ||
                settled && !node.Alive(now)) _peers.Remove(peer.Node.NodeId);
        foreach (var node in nodes.Where(node => node.NodeId != nodeId && node.Alive(now)))
            if (_peers.TryGetValue(node.NodeId, out var peer)) peer.Node = node;
            else _peers[node.NodeId] = new(node, exchange);
    }

    /// <summary>节点已经主动停止，不再等待它。</summary>
    internal void Leave(string node) => _peers.Remove(node);

    /// <summary>重新开始一次中断，此前的联系结果都不再有效。</summary>
    internal void Reset(long now)
    {
        foreach (var peer in _peers.Values)
        {
            (peer.Checked, peer.Connected, peer.Up, peer.BeatsSent, peer.Contacts) = (false, false, false, now, []);
            peer.Pending.Clear();
        }
        _blocked = true;
    }

    internal void Enqueue(InstanceKey key)
    {
        foreach (var peer in _peers.Values) peer.Pending.Add(key);
    }

    /// <summary>不能代替数据库的原因，可以代替时为空。</summary>
    /// <param name="age">本节点距最近一次与数据库核对的时长。</param>
    internal string? Obstacle(TimeSpan age)
    {
        var obstacle = Examine(age);
        _blocked = obstacle is not null;
        return obstacle;
    }

    private string? Examine(TimeSpan age)
    {
        var connected = _peers.Values.Where(peer => peer.Connected).ToArray();
        // 让应用改用仍能访问数据库的节点，避免同一个服务在不同节点上看到不同的实例。
        if (connected.Any(peer => peer.Up)) return "其他节点仍能访问数据库";
        if ((connected.Count(IsMutual) + 1) * 2 <= _peers.Count + 1) return "联系不上多数节点";
        // 每个节点只发送自己受理的变更。缺少任何一个在线节点的登记，都会把仍在运行的实例当作不存在。
        var (reached, gap) = (Reached, _blocked ? MaxSilence : MaxGap);
        if (_peers.Values.Any(peer => !Heard(peer, peer.Connected ? MaxSilence : gap) && (peer.Connected || reached.Contains(peer.Node.NodeId))))
            return "还没有收齐其他节点的登记";
        return connected.Any(peer => age - peer.Age > MaxLag) ? "本节点的登记已经过时" : null;
    }
}
