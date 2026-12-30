using Orbit.Application.Abstractions;
using Orbit.Domain.Clusters;
using Orbit.Domain.Common;

namespace Orbit.Application.Clusters;

/// <summary>维护服务端节点在共享库中的租约。每个启动进程使用独立会话。</summary>
public sealed class ClusterManager(IOrbitStore store, Deployment deployment)
{
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    // 空串是集群管理操作专用的锁键，业务命名空间不能为空。
    private const string ClusterGuard = "";

    /// <summary>在集群锁内校验同名节点、清理无效数据、确保默认空间存在并登记本次启动。</summary>
    public Task<bool> Join(CancellationToken cancel) =>
        store.Write(deployment.ClusterId, ClusterGuard, async db =>
        {
            if (db.Lease != deployment.Lease)
                throw new InvalidOperationException("入群时检测到租约策略发生变化，请核对部署设置。");
            if (!deployment.Standalone && (await db.Node(deployment.NodeId))?.Alive(db.Now) == true)
                throw new InvalidOperationException("同一集群内已有同名在线节点，请修改 Orbit__NodeId。");
            // 单机重启会重置临时实例。集群节点加入时必须保留其他节点仍在续约的记录。
            await db.Sweep(deployment.Standalone);
            if (!(await db.Spaces()).Any(s => s.NamespaceId == "public"))
                await db.PutSpace(new("public", "默认命名空间"));
            await db.SaveNode(Self(db.Now));
            return true;
        }, cancel);

    /// <summary>只有本次启动仍持有节点记录时才续期。返回 false 表示当前进程应停止服务。</summary>
    public Task<bool> Renew(bool sweep, CancellationToken cancel) =>
        store.Write(deployment.ClusterId, ClusterGuard, async db =>
        {
            var node = await db.Node(deployment.NodeId);
            // 即便节点名相同，旧进程也不能接管已经由新进程持有的记录。
            if (node?.SessionId != _sessionId) return false;
            await db.SaveNode(Self(db.Now));
            if (sweep) await db.Sweep(false);
            return true;
        }, cancel);

    /// <summary>正常停机时提前释放本次会话。异常退出则等待租约超时。</summary>
    public Task<bool> Leave(CancellationToken cancel) =>
        store.Write(deployment.ClusterId, ClusterGuard, async db =>
        {
            await db.ReleaseNode(deployment.NodeId, _sessionId);
            return true;
        }, cancel);

    /// <summary>按集群汇总在线数。all 只能由入口按管理员权限开启。</summary>
    public Task<ClusterSummary[]> Clusters(bool all, CancellationToken cancel) =>
        store.Read(deployment.ClusterId, async db => (await db.Nodes(all))
            .GroupBy(n => n.ClusterId).OrderBy(g => g.Key)
            .Select(g => new ClusterSummary(g.Key, g.Count(n => n.Alive(db.Now)), g.Count())).ToArray(), cancel);

    /// <summary>以同次查询的时间判定节点是否在线。</summary>
    internal static NodeView View(Member n, long now) =>
        new(n.ClusterId, n.NodeId, n.Address, n.Version, n.LastSeen, n.Alive(now));

    /// <summary>以数据库时间生成本节点记录，进程内多次续约使用相同的会话标识。</summary>
    private Member Self(long now) => new(deployment.ClusterId, deployment.NodeId, deployment.Address,
        deployment.Version, now, deployment.NodeTimeoutMs, _sessionId);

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

    /// <summary>就绪判断同时确认存储可达、当前会话仍是租约持有者，且尚未达到数据库时间的过期边界。</summary>
    public Task<bool> OwnsLease(CancellationToken cancel) => store.Read(deployment.ClusterId, async db =>
    {
        var node = await db.Node(deployment.NodeId);
        return node is not null && node.SessionId == _sessionId && node.Alive(db.Now);
    }, cancel);
}
