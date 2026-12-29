namespace Orbit.Application.Operations;

public sealed record ClusterSummary(string ClusterId, int OnlineNodes, int TotalNodes);
public sealed record NodeView(string ClusterId, string NodeId, string Address, string Version, long LastSeen, bool Online);

public sealed class ClusterManager(IOrbitStore store, Deployment deployment)
{
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private const string ClusterGuard = "";

    public Task<bool> Join(CancellationToken cancel) =>
        store.Write(deployment.ClusterId, ClusterGuard, async db =>
        {
            var live = (await db.Nodes()).Where(n => n.Alive(db.Now)).ToArray();
            if (!deployment.Standalone && live.Any(n => n.NodeId == deployment.NodeId))
                throw new InvalidOperationException("同一集群内已有同名在线节点，请修改 Orbit__NodeId。");
            await db.Sweep(deployment.Standalone);
            if (!(await db.Spaces()).Any(s => s.NamespaceId == "public"))
                await db.PutSpace(new("public", "默认命名空间"));
            await db.SaveNode(Self(db.Now));
            return true;
        }, cancel);

    public Task<bool> Renew(bool sweep, CancellationToken cancel) =>
        store.Write(deployment.ClusterId, ClusterGuard, async db =>
        {
            var node = (await db.Nodes()).FirstOrDefault(n => n.NodeId == deployment.NodeId);
            if (node?.SessionId != _sessionId) return false;
            await db.SaveNode(Self(db.Now));
            if (sweep) await db.Sweep(false);
            return true;
        }, cancel);

    public Task<bool> Leave(CancellationToken cancel) =>
        store.Write(deployment.ClusterId, ClusterGuard, async db =>
        {
            await db.ReleaseNode(deployment.NodeId, _sessionId);
            return true;
        }, cancel);

    public Task<ClusterSummary[]> Clusters(bool all, CancellationToken cancel) =>
        store.Read(deployment.ClusterId, async db => (await db.Nodes(all))
            .GroupBy(n => n.ClusterId).OrderBy(g => g.Key)
            .Select(g => new ClusterSummary(g.Key, g.Count(n => n.Alive(db.Now)), g.Count())).ToArray(), cancel);

    internal static NodeView View(Member n, long now) =>
        new(n.ClusterId, n.NodeId, n.Address, n.Version, n.LastSeen, n.Alive(now));

    private Member Self(long now) => new(deployment.ClusterId, deployment.NodeId, deployment.Address,
        deployment.Version, now, deployment.NodeTimeoutMs, _sessionId);
}
