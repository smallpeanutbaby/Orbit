namespace Orbit.Infrastructure.Persistence;

internal sealed partial class SqlSession
{
    public Task<List<Member>> Nodes(bool allClusters = false) => Query<Member>("""
        SELECT cluster_id AS ClusterId, node_id AS NodeId, address, version_text AS Version,
               last_seen AS LastSeen, timeout_ms AS TimeoutMs, session_id AS SessionId
        FROM orbit_nodes
        """ + (allClusters ? "" : " WHERE cluster_id=@cluster") + " ORDER BY cluster_id,node_id", new { cluster });

    public async Task SaveNode(Member node)
    {
        var args = new { cluster, node.NodeId, node.Address, node.Version, node.LastSeen, node.TimeoutMs, node.SessionId };
        var clause = dialect.Engine == Engine.MySQL
            ? " ON DUPLICATE KEY UPDATE " : " ON CONFLICT(cluster_id,node_id) DO UPDATE SET ";
        await Execute("""
            INSERT INTO orbit_nodes(cluster_id,node_id,address,version_text,last_seen,timeout_ms,session_id)
            VALUES(@cluster,@NodeId,@Address,@Version,@LastSeen,@TimeoutMs,@SessionId)
            """ + clause + "address=@Address,version_text=@Version,last_seen=@LastSeen,timeout_ms=@TimeoutMs,session_id=@SessionId", args);
    }

    public Task ReleaseNode(string nodeId, string sessionId) => Execute("""
        UPDATE orbit_nodes SET last_seen=0 WHERE cluster_id=@cluster AND node_id=@nodeId AND session_id=@sessionId
        """, new { cluster, nodeId, sessionId });

    public async Task Sweep(bool resetEphemeral)
    {
        await Execute("DELETE FROM orbit_hosts WHERE cluster_id=@cluster AND ephemeral=1 AND last_beat<=@cutoff",
            new { cluster, cutoff = resetEphemeral ? long.MaxValue : Now - Lease.ExpireAfterMs });
        await Execute("DELETE FROM orbit_events WHERE cluster_id=@cluster AND created_at<@cutoff",
            new { cluster, cutoff = Now - 30L * 86400000 });
    }

    public async Task<List<Space>> Spaces()
    {
        var spaces = await Query<Space>("SELECT ns AS NamespaceId,description FROM orbit_spaces WHERE cluster_id=@cluster",
            new { cluster });
        var used = await Query<string>("""
            SELECT ns FROM orbit_versions WHERE cluster_id=@cluster AND live=1
            UNION SELECT ns FROM orbit_hosts WHERE cluster_id=@cluster AND (ephemeral=0 OR last_beat>@cutoff)
            """, new { cluster, cutoff = Now - Lease.ExpireAfterMs });
        return spaces.Concat(used.Select(id => new Space(id, ""))).DistinctBy(s => s.NamespaceId)
            .OrderBy(s => s.NamespaceId, StringComparer.Ordinal).ToList();
    }

    public Task PutSpace(Space space)
    {
        var clause = dialect.Engine == Engine.MySQL
            ? " ON DUPLICATE KEY UPDATE " : " ON CONFLICT(cluster_id,ns) DO UPDATE SET ";
        return Execute("INSERT INTO orbit_spaces(cluster_id,ns,description) VALUES(@cluster,@ns,@description)" +
            clause + "description=@description", new { cluster, ns = space.NamespaceId, description = space.Description });
    }

    public Task DropSpace(string ns) =>
        Execute("DELETE FROM orbit_spaces WHERE cluster_id=@cluster AND ns=@ns", new { cluster, ns });

    public async Task<bool> ContainsData(string ns) =>
        await db.ExecuteScalarAsync<int>(Command("""
            SELECT CASE WHEN EXISTS(SELECT 1 FROM orbit_versions WHERE cluster_id=@cluster AND ns=@ns AND live=1)
              OR EXISTS(SELECT 1 FROM orbit_hosts WHERE cluster_id=@cluster AND ns=@ns AND (ephemeral=0 OR last_beat>@cutoff))
            THEN 1 ELSE 0 END
            """, new { cluster, ns, cutoff = Now - Lease.ExpireAfterMs })) != 0;

    public Task Audit(string ns, string action, string target, string actor) => Execute("""
        INSERT INTO orbit_events(cluster_id,ns,event_name,target,actor,created_at,node_id)
        VALUES(@cluster,@ns,@action,@target,@actor,@now,@node)
        """, new { cluster, ns, action, target, actor, now = Now, node = SourceNode });

    public Task<List<AuditEntry>> Events(string ns) => Query<AuditEntry>("""
        SELECT event_id AS Id,ns AS NamespaceId,event_name AS Action,target,actor,created_at AS CreatedAt,
        node_id AS NodeId FROM orbit_events WHERE cluster_id=@cluster AND ns=@ns ORDER BY event_id DESC LIMIT 100
        """, new { cluster, ns });
}
