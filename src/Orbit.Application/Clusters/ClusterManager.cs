using System.Diagnostics;
using System.Security.Cryptography;
using Orbit.Application.Abstractions;
using Orbit.Application.Runtime;
using Orbit.Domain.Clusters;
using Orbit.Domain.Common;

namespace Orbit.Application.Clusters;

/// <summary>维护服务端节点在共享库中的租约。每个启动进程使用独立会话。</summary>
public sealed class ClusterManager(IOrbitStore store, Deployment deployment)
{
    /// <summary>本次启动的标识。节点之间的消息用它签名，必须无法猜测。</summary>
    public string SessionId { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    // 空串是集群管理操作专用的锁键，业务命名空间不能为空。
    private const string ClusterGuard = "";
    private static readonly TimeSpan TakeoverPoll = TimeSpan.FromMilliseconds(500);

    /// <summary>加入集群。上次异常退出留下的同名记录还没有到期时，等它到期后接管。</summary>
    /// <param name="waiting">开始等待时调用一次，参数为旧记录的超时时间。</param>
    /// <param name="cancel">进程停止时结束等待。</param>
    /// <exception cref="InvalidOperationException">同名节点仍在续约，说明两个进程使用了相同的标识。</exception>
    public async Task Join(Action<TimeSpan>? waiting, CancellationToken cancel)
    {
        if (await TryJoin(cancel) is not { } holder) return;
        var (timeout, started) = (TimeSpan.FromMilliseconds(holder.TimeoutMs), Stopwatch.GetTimestamp());
        waiting?.Invoke(timeout);
        while (true)
        {
            var overdue = Stopwatch.GetElapsedTime(started) > timeout;
            await Task.Delay(TakeoverPoll, cancel);
            if (await TryJoin(cancel) is not { } current) return;
            // 记录有变化说明对方仍在运行。没有变化却迟迟不到期，说明数据库时间回退过。
            if (current != holder) throw new InvalidOperationException("同一集群内已有同名在线节点，请修改 Orbit__NodeId。");
            if (overdue) throw new InvalidOperationException("同名节点的旧记录超时后仍未到期，请检查数据库服务器的时间。");
        }
    }

    /// <summary>在集群锁内校验同名节点、清理无效数据、确保默认空间存在并登记本次启动。返回仍未到期的同名记录。</summary>
    private Task<Member?> TryJoin(CancellationToken cancel) =>
        store.Write<Member?>(deployment.ClusterId, ClusterGuard, async db =>
        {
            if (db.Lease != deployment.Lease)
                throw new InvalidOperationException("入群时检测到租约策略发生变化，请核对部署设置。");
            if (!deployment.Standalone && await db.Node(deployment.NodeId) is { } holder && holder.Alive(db.Now)) return holder;
            // 单机重启会重置临时实例。集群节点加入时必须保留其他节点仍在续约的记录。
            await db.Sweep(deployment.Standalone);
            if (!(await db.Spaces()).Any(s => s.NamespaceId == "public"))
                await db.PutSpace(new("public", "默认命名空间"));
            await db.SaveNode(Self(db.Now));
            return null;
        }, cancel);

    /// <summary>只有本次启动仍持有节点记录时才续期，同时取回迁移连接的要求和运行设置。返回空表示当前进程应停止服务。</summary>
    /// <param name="sweep">是否顺便清理到期的临时实例。</param>
    /// <param name="streams">本节点当前的 SSE 连接数。</param>
    /// <param name="settings">本节点已经生效的运行设置修订号。</param>
    /// <param name="cancel">进程停止时结束等待。</param>
    public Task<NodeOrder?> Renew(bool sweep, long streams, long settings, CancellationToken cancel) =>
        store.Write<NodeOrder?>(deployment.ClusterId, ClusterGuard, async db =>
        {
            var node = await db.Node(deployment.NodeId);
            // 即便节点名相同，旧进程也不能接管已经由新进程持有的记录。
            if (node?.SessionId != SessionId) return null;
            // 实例心跳先锁实例，再读取节点的续约时间。这里也要先处理实例，顺序相反时 SQL Server 会死锁。
            if (sweep) await db.Sweep(false);
            await db.SaveNode(Self(db.Now) with { Streams = streams, DrainSession = node.DrainSession, SettingsRevision = settings });
            // 其他节点都离线或也在迁出时，连接没有去处，先恢复接收。
            var draining = node.Draining &&
                (await db.Nodes()).Any(other => other.NodeId != node.NodeId && CanReceive(other, db.Now));
            return new(draining, (int)Math.Min(node.MoveCount ?? 0, int.MaxValue), await ReadRuntime(db));
        }, cancel);

    /// <summary>读取本节点应当使用的运行设置，启动时在受理请求之前生效。</summary>
    public Task<RuntimeOrder> Runtime(CancellationToken cancel) => store.Read(deployment.ClusterId, ReadRuntime, cancel);

    private async Task<RuntimeOrder> ReadRuntime(IReadSession db) =>
        RuntimeOrder.From(await db.RuntimeRecords(deployment.NodeId), deployment.NodeId, db.Now);

    private static bool CanReceive(Member node, long now) => node.Alive(now) && !node.Draining;

    /// <summary>正常停机时提前释放本次会话。异常退出则等待租约超时。</summary>
    public Task<bool> Leave(CancellationToken cancel) =>
        store.Write(deployment.ClusterId, ClusterGuard, async db =>
        {
            await db.ReleaseNode(deployment.NodeId, SessionId);
            return true;
        }, cancel);

    /// <summary>按集群汇总在线数。all 只能由入口按管理员权限开启。</summary>
    public Task<ClusterSummary[]> Clusters(bool all, CancellationToken cancel) =>
        store.Read(deployment.ClusterId, async db => (await db.Nodes(all))
            .GroupBy(n => n.ClusterId).OrderBy(g => g.Key)
            .Select(g => new ClusterSummary(g.Key, g.Count(n => n.Alive(db.Now)), g.Count())).ToArray(), cancel);

    /// <summary>以同次查询的时间判定节点是否在线。</summary>
    internal static NodeView View(Member n, long now) =>
        new(n.ClusterId, n.NodeId, n.Address, n.Version, n.LastSeen, n.Alive(now),
            n.Alive(now) ? n.Streams : null, n.Alive(now) && n.Draining);

    /// <summary>以数据库时间生成本节点记录，进程内多次续约使用相同的会话标识。</summary>
    private Member Self(long now) => new(deployment.ClusterId, deployment.NodeId, deployment.Address,
        deployment.Version, now, deployment.NodeTimeoutMs, SessionId, Streams: 0,
        PeerAddress: deployment.PeerAddress, SettingsRevision: 0);

    /// <summary>在同一把集群锁下判断和移除离线节点，禁止删除仍持有租约的成员。</summary>
    public Task Retire(UserScope scope, string nodeId, CancellationToken cancel) =>
        store.Write(scope.ClusterId, ClusterGuard, async db =>
        {
            var node = await db.Node(nodeId) ?? throw new Fault(ErrorCode.NodeNotFound, "节点不存在。");
            if (node.Alive(db.Now)) throw new Fault(ErrorCode.NodeOnline, "请先停止节点，等待其离线。");
            await db.DropNode(nodeId);
            await db.Audit("public", "node.retire", nodeId, scope.Actor);
            return true;
        }, cancel);

    /// <summary>要求节点迁出全部 SSE 连接并停止接收，或者取消。节点在下一次续约时执行，重启后自动恢复接收。</summary>
    /// <exception cref="Fault">节点离线、版本过旧，或没有其他节点可以接收连接。</exception>
    public Task Drain(UserScope scope, string nodeId, bool draining, CancellationToken cancel) =>
        store.Write(scope.ClusterId, ClusterGuard, async db =>
        {
            var nodes = await db.Nodes();
            var node = nodes.Find(item => item.NodeId == nodeId) ?? throw new Fault(ErrorCode.NodeNotFound, "节点不存在。");
            if (node.Draining == draining) return true;
            if (draining)
            {
                if (!node.Alive(db.Now)) throw new Fault(ErrorCode.NodeNotMovable, "节点已经离线，不需要迁移连接。");
                if (node.Streams is null) throw new Fault(ErrorCode.NodeNotMovable, "节点的版本不支持迁移连接，请先升级。");
                if (!nodes.Any(other => other.NodeId != nodeId && CanReceive(other, db.Now)))
                    throw new Fault(ErrorCode.NodeNotMovable, "没有其他在线节点可以接收连接。");
            }
            await db.SaveNode(node with { DrainSession = draining ? node.SessionId : null });
            await db.Audit("public", draining ? "node.drain" : "node.resume", nodeId, scope.Actor);
            return true;
        }, cancel);

    /// <summary>请连接数高于平均值的节点迁出多余的 SSE 连接。正在迁出全部连接的节点不参与。</summary>
    /// <exception cref="Fault">可以参与的节点少于两个。</exception>
    public Task<NodeMove[]> Balance(UserScope scope, CancellationToken cancel) =>
        store.Write(scope.ClusterId, ClusterGuard, async db =>
        {
            var nodes = (await db.Nodes()).Where(node => CanReceive(node, db.Now) && node.Streams is not null).ToArray();
            if (nodes.Length < 2) throw new Fault(ErrorCode.NodeNotMovable, "至少需要两个可以接收连接的在线节点。");
            var total = nodes.Sum(node => node.Streams!.Value);
            var level = (total + nodes.Length - 1) / nodes.Length;
            var moves = nodes.Select(node =>
                new NodeMove(node.NodeId, node.Streams!.Value, Math.Max(0, node.Streams!.Value - level))).ToArray();
            foreach (var (node, move) in nodes.Zip(moves))
                // 覆盖还没有取走的要求，重复操作不会累加。
                if (move.Move != (node.MoveCount ?? 0)) await db.SaveNode(node with { MoveCount = move.Move });
            if (moves.Any(move => move.Move > 0))
                await db.Audit("public", "node.balance", $"{moves.Sum(move => move.Move)}", scope.Actor);
            return moves;
        }, cancel);

    /// <summary>就绪判断同时确认存储可达、当前会话仍是租约持有者，且尚未达到数据库时间的过期边界。</summary>
    public Task<bool> OwnsLease(CancellationToken cancel) => store.Read(deployment.ClusterId, async db =>
    {
        var node = await db.Node(deployment.NodeId);
        return node is not null && node.SessionId == SessionId && node.Alive(db.Now);
    }, cancel);
}
