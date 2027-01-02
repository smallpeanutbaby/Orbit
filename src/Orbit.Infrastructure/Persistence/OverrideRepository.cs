using Orbit.Domain.Naming;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Persistence;

/// <summary>保存管理员对实例的覆盖。主键与实例相同，实例过期或注销后记录仍然保留。</summary>
internal sealed class OverrideRepository(SqlSessionContext context)
{
    private const string Columns = """
        SELECT ns AS NamespaceId,grp AS GroupName,service_name AS ServiceName,zone_name AS ClusterName,
        ip,port,profile AS Content,actor,updated_at AS UpdatedAt FROM orbit_overrides
        """;

    /// <summary>按主键查询，参数 ids 为实例键的摘要。</summary>
    internal static string ByKeys(SqlSessionContext context) => Columns + " WHERE record_key" + context.Dialect.AnyKey("@ids");

    public async Task<List<InstanceOverride>> List(IReadOnlyCollection<InstanceKey> keys)
    {
        if (keys.Count == 0) return [];
        var ids = keys.Select(key => RecordKey.Host(context.Cluster, key)).ToArray();
        return (await context.Query<OverrideRow>(ByKeys(context), new { ids })).ConvertAll(row => row.Map());
    }

    public async Task<List<InstanceOverride>> List(string ns, ServiceKey? service)
    {
        var sql = Columns + " WHERE cluster_id=@cluster AND ns=@ns";
        if (service.HasValue) sql += " AND grp=@grp AND service_name=@name";
        return (await context.Query<OverrideRow>(sql,
            new { cluster = context.Cluster, ns, grp = service?.GroupName, name = service?.ServiceName })).ConvertAll(row => row.Map());
    }

    public Task Save(InstanceOverride item)
    {
        var (service, zone, ip, port) = item.Key;
        var sql = context.Dialect.Upsert("""
            INSERT INTO orbit_overrides(record_key,cluster_id,ns,grp,service_name,zone_name,ip,port,profile,actor,updated_at)
            VALUES(@id,@cluster,@ns,@grp,@service,@zone,@ip,@port,@profile,@actor,@updated)
            """, "orbit_overrides", "record_key", "record_key=@id", "profile=@profile,actor=@actor,updated_at=@updated");
        return context.Post(sql, ("id", RecordKey.Host(context.Cluster, item.Key)), ("cluster", context.Cluster),
            ("ns", service.NamespaceId), ("grp", service.GroupName), ("service", service.ServiceName), ("zone", zone), ("ip", ip),
            ("port", port), ("profile", OverrideRow.Serialize(item)), ("actor", item.Actor), ("updated", item.UpdatedAt));
    }

    public async Task Remove(IReadOnlyCollection<InstanceKey> keys)
    {
        var ids = keys.Select(key => RecordKey.Host(context.Cluster, key)).ToArray();
        if (ids.Length > 0) await context.Post("DELETE FROM orbit_overrides WHERE record_key" + context.Dialect.AnyKey("@ids"), ("ids", ids));
    }
}
