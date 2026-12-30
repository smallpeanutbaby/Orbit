using Orbit.Domain.Auditing;

namespace Orbit.Infrastructure.Persistence;

/// <summary>管理操作审计。跨集群管理时，事件属于目标集群，来源是实际接收请求的节点。</summary>
internal sealed class AuditRepository(SqlSessionContext context, string sourceNode)
{
    /// <summary>随业务变更写入动作、目标标识、操作者角色和入口节点，不保存配置正文。</summary>
    public Task Append(string ns, string action, string target, string actor, long now) => context.Execute("""
        INSERT INTO orbit_events(cluster_id,ns,event_name,target,actor,created_at,node_id)
        VALUES(@cluster,@ns,@action,@target,@actor,@now,@node)
        """, new { cluster = context.Cluster, ns, action, target, actor, now, node = sourceNode });

    /// <summary>按事件号倒序读取命名空间最近 100 条事件，供控制台概览使用。</summary>
    public Task<List<AuditEntry>> Recent(string ns) => Page(ns, null, 100);

    /// <summary>事件号严格递减。新记录不会把已浏览的事件挤进下一页。</summary>
    public Task<List<AuditEntry>> Page(string ns, long? before, int limit)
    {
        const string query = """
            SELECT event_id AS Id,ns AS NamespaceId,event_name AS Action,target,actor,created_at AS CreatedAt,
            node_id AS NodeId FROM orbit_events WHERE cluster_id=@cluster AND ns=@ns
            """;
        var filter = before.HasValue ? " AND event_id < @before" : "";
        return context.Query<AuditEntry>(query + filter + " ORDER BY event_id DESC" + context.Dialect.Page("@limit"),
            new { cluster = context.Cluster, ns, before, limit });
    }

    /// <summary>按目标集群删除早于保留边界的审计记录。</summary>
    public Task RemoveBefore(long cutoff) =>
        context.Execute("DELETE FROM orbit_events WHERE cluster_id=@cluster AND created_at<@cutoff",
            new { cluster = context.Cluster, cutoff });
}
