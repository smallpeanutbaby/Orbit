using System.Text.Json;
using Orbit.Application.Runtime;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Persistence;

/// <summary>保存运行中修改的设置，每个集群一份，每个节点最多一份。</summary>
internal sealed class RuntimeRepository(SqlSessionContext context)
{
    public async Task<List<RuntimeRecord>> List(string? nodeId)
    {
        var sql = "SELECT node_id AS NodeId,content,revision,updated_at AS UpdatedAt,actor FROM orbit_runtime WHERE cluster_id=@cluster";
        if (nodeId is not null) sql += " AND (node_id=@all OR node_id=@nodeId)";
        return (await context.Query<RuntimeRow>(sql, new { cluster = context.Cluster, all = RuntimeRecord.Cluster, nodeId }))
            .ConvertAll(row => row.Map());
    }

    public Task Save(RuntimeRecord record) => context.Execute(context.Dialect.Upsert("""
        INSERT INTO orbit_runtime(cluster_id,node_id,content,revision,updated_at,actor)
        VALUES(@cluster,@NodeId,@content,@Revision,@UpdatedAt,@Actor)
        """, "orbit_runtime", "cluster_id,node_id", "cluster_id=@cluster AND node_id=@NodeId",
        "content=@content,revision=@Revision,updated_at=@UpdatedAt,actor=@Actor"), new
    {
        cluster = context.Cluster, record.NodeId, content = JsonSerializer.Serialize(record.Settings, JsonSerializerOptions.Web),
        record.Revision, record.UpdatedAt, record.Actor
    });

    public Task Remove(string nodeId) => context.Execute(
        "DELETE FROM orbit_runtime WHERE cluster_id=@cluster AND node_id=@nodeId", new { cluster = context.Cluster, nodeId });
}
