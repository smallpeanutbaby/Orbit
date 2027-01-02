using Orbit.Application.Clusters;
using Orbit.Infrastructure.Consensus;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Recovery;

/// <summary>停机变更集群租约。与入群、续约共用集群锁，拒绝仍有在线节点的操作。</summary>
public static class LeaseMaintenance
{
    /// <summary>旧临时记录的存活标准已经改变，移除后由客户端重新登记。保留持久实例。</summary>
    public static async Task Update(DatabaseOptions database, Deployment server, IWriteConsensus consensus, CancellationToken ct)
    {
        if (server.Standalone) throw new InvalidOperationException("单机租约在重启时生效。");
        await using var db = database.Create();
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var sql = new SqlDialect(database.Engine);
        var cluster = server.ClusterId;
        var context = new SqlSessionContext(db, tx, sql, cluster, true, ct);
        await context.LockScope("");
        var now = await context.Scalar<long>(sql.Clock);
        var nodes = new NodeRepository(context);
        var old = await nodes.ReadLease();
        if ((await nodes.List(false)).Any(n => n.Alive(now)))
            throw new InvalidOperationException("变更集群策略前必须停止所有节点。");
        if (await context.Scalar<int>("SELECT 1 FROM orbit_clusters WHERE cluster_id=@cluster AND standalone=0",
                new { cluster }) != 1) throw new InvalidOperationException("目标不是集群部署。");
        if (old == server.Lease) return;
        var role = await context.Scalar<string>("SELECT role_name FROM orbit_replica WHERE slot_id=1");
        if (role != "primary") throw new InvalidOperationException("不能在备库执行租约变更。");
        await context.Execute("DELETE FROM orbit_nodes WHERE cluster_id=@cluster", new { cluster });
        await new InstanceRepository(context).RemoveExpired(long.MaxValue);
        await context.Execute("""
            UPDATE orbit_clusters SET unhealthy_ms=@UnhealthyAfterMs,expire_ms=@ExpireAfterMs WHERE cluster_id=@cluster
            """, new { cluster, server.Lease.UnhealthyAfterMs, server.Lease.ExpireAfterMs });
        await new AuditRepository(context, server.NodeId).Append("public", "cluster.lease",
            $"{old.UnhealthyAfterMs}/{old.ExpireAfterMs} -> {server.Lease.UnhealthyAfterMs}/{server.Lease.ExpireAfterMs}",
            "system:operator", now);
        await ConsensusRepository.Confirm(context, consensus, ct);
        await context.Flush();
        await tx.CommitAsync(ct);
    }
}
