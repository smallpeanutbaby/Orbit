using Orbit.Domain.Clusters;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Persistence;

/// <summary>读取集群策略并在集群作用域锁内维护成员会话与租约。</summary>
internal sealed class NodeRepository(SqlSessionContext context)
{
    /// <summary>读取节点记录，包括已离线的节点。调用方负责授权跨集群查询，并按各节点的超时判断在线状态。</summary>
    public Task<List<Member>> List(bool allClusters) => context.Query<Member>("""
        SELECT cluster_id AS ClusterId, node_id AS NodeId, address, version_text AS Version,
               last_seen AS LastSeen, timeout_ms AS TimeoutMs, session_id AS SessionId,
               streams, drain_session AS DrainSession, move_count AS MoveCount, peer_address AS PeerAddress,
               settings_revision AS SettingsRevision
        FROM orbit_nodes
        """ + (allClusters ? "" : " WHERE cluster_id=@cluster") + " ORDER BY cluster_id,node_id", new { cluster = context.Cluster });

    /// <summary>以集群和节点 ID 定位成员。应用层先在集群锁内核对会话，再写入本次启动或续约的信息。</summary>
    public async Task Save(Member node)
    {
        var args = new
        {
            cluster = context.Cluster, node.NodeId, node.Address, node.Version,
            node.LastSeen, node.TimeoutMs, node.SessionId, node.Streams, node.DrainSession, node.MoveCount, node.PeerAddress, node.SettingsRevision
        };
        var sql = context.Dialect.Upsert("""
            INSERT INTO orbit_nodes(cluster_id,node_id,address,version_text,last_seen,timeout_ms,session_id,
                streams,drain_session,move_count,peer_address,settings_revision)
            VALUES(@cluster,@NodeId,@Address,@Version,@LastSeen,@TimeoutMs,@SessionId,@Streams,@DrainSession,@MoveCount,@PeerAddress,@SettingsRevision)
            """, "orbit_nodes", "cluster_id,node_id", "cluster_id=@cluster AND node_id=@NodeId",
            "address=@Address,version_text=@Version,last_seen=@LastSeen,timeout_ms=@TimeoutMs,session_id=@SessionId," +
            "streams=@Streams,drain_session=@DrainSession,move_count=@MoveCount,peer_address=@PeerAddress,settings_revision=@SettingsRevision");
        await context.Execute(sql, args);
    }

    /// <summary>正常退出时把本次会话标为离线，保留成员记录。会话条件防止旧进程误释放同名新进程的租约。</summary>
    public Task Release(string nodeId, string sessionId) => context.Execute("""
        UPDATE orbit_nodes SET last_seen=0 WHERE cluster_id=@cluster AND node_id=@nodeId AND session_id=@sessionId
        """, new { cluster = context.Cluster, nodeId, sessionId });

    /// <summary>跨集群管理时查找目标集群的实例租约，避免套用入口节点的阈值。</summary>
    public async Task<LeasePolicy> ReadLease()
    {
        var row = await context.One<PolicyRow>(
            "SELECT unhealthy_ms AS Unhealthy,expire_ms AS Expiry FROM orbit_clusters WHERE cluster_id=@cluster",
            new { cluster = context.Cluster }) ?? throw new Fault(ErrorCode.ClusterNotFound, "服务端集群不存在。");
        return new LeasePolicy(row.Unhealthy, row.Expiry);
    }

    /// <summary>集群中最近一次节点续约的时间。没有记录，或所有节点都已正常退出时为零。</summary>
    internal Task<long> LastSeen() => context.Scalar<long>(
        "SELECT COALESCE(MAX(last_seen),0) FROM orbit_nodes WHERE cluster_id=@cluster", new { cluster = context.Cluster });

    /// <summary>锁内按联合主键查找目标，避免节点数增加时心跳成本线性上升。</summary>
    internal Task<Member?> Find(string nodeId) => context.One<Member>("""
        SELECT cluster_id AS ClusterId, node_id AS NodeId, address, version_text AS Version,
               last_seen AS LastSeen, timeout_ms AS TimeoutMs, session_id AS SessionId,
               streams, drain_session AS DrainSession, move_count AS MoveCount, peer_address AS PeerAddress,
               settings_revision AS SettingsRevision
        FROM orbit_nodes WHERE cluster_id=@cluster AND node_id=@nodeId
        """, new { cluster = context.Cluster, nodeId });

    /// <summary>调用方持有集群锁，新会话不能在判断与移除之间加入。</summary>
    internal Task Drop(string nodeId) => context.Execute(
        "DELETE FROM orbit_nodes WHERE cluster_id=@cluster AND node_id=@nodeId", new { cluster = context.Cluster, nodeId });
}
