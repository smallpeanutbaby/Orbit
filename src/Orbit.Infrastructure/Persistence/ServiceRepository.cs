using Orbit.Domain.Naming;
using Orbit.Infrastructure.Database;

namespace Orbit.Infrastructure.Persistence;

/// <summary>保存服务设置。实例表不引用此表，没有设置的服务照常注册和查询。</summary>
internal sealed class ServiceRepository(SqlSessionContext context)
{
    private sealed record Row(string GroupName, string ServiceName, double ProtectThreshold, string Description);

    /// <summary>读取命名空间内的设置，可以限定分组和服务名。</summary>
    public async Task<List<ServiceSettings>> List(string ns, string? group, string[]? services)
    {
        var sql = """
            SELECT grp AS GroupName,service_name AS ServiceName,protect_threshold AS ProtectThreshold,description
            FROM orbit_services WHERE cluster_id=@cluster AND ns=@ns
            """;
        if (group is not null) sql += " AND grp=@group";
        if (services is not null)
            sql += " AND service_name" + (context.Dialect.Engine == Engine.PostgreSQL ? "=ANY(@services)" : " IN @services");
        var rows = await context.Query<Row>(sql, new { cluster = context.Cluster, ns, group, services });
        return rows.Select(row => new ServiceSettings(new(ns, row.GroupName, row.ServiceName), row.ProtectThreshold, row.Description)).ToList();
    }

    public Task Save(ServiceSettings settings)
    {
        var sql = context.Dialect.Upsert("""
            INSERT INTO orbit_services(record_key,cluster_id,ns,grp,service_name,protect_threshold,description)
            VALUES(@id,@cluster,@ns,@grp,@name,@ProtectThreshold,@Description)
            """, "orbit_services", "record_key", "record_key=@id", "protect_threshold=@ProtectThreshold,description=@Description");
        var (ns, grp, name) = settings.Service;
        return context.Execute(sql, new
        {
            id = RecordKey.Service(context.Cluster, settings.Service), cluster = context.Cluster, ns, grp, name,
            settings.ProtectThreshold, settings.Description
        });
    }

    public async Task<bool> Remove(ServiceKey service) => await context.Execute(
        $"DELETE FROM orbit_services WHERE record_key={context.Dialect.Key("@id")} AND cluster_id=@cluster",
        new { id = RecordKey.Service(context.Cluster, service), cluster = context.Cluster }) > 0;
}
