using System.Text.Json;
using Orbit.Domain.Naming;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Persistence;

/// <summary>实例仓储只读写存储状态，实例是否过期、是否可用由上层判断。</summary>
internal sealed class InstanceRepository(SqlSessionContext context)
{
    // zone_name 表示实例所属的服务集群，cluster_id 则限定服务端的数据范围。
    private const string HostSql = """
        SELECT ns AS NamespaceId,grp AS GroupName,service_name AS ServiceName,zone_name AS ClusterName,
        ip,port,weight,enabled,healthy,ephemeral,metadata,last_beat AS LastBeat FROM orbit_hosts
        """;

    /// <summary>按完整身份查询实例。写事务中锁定已有行，防止心跳与人工修改相互覆盖。</summary>
    public async Task<Instance?> Find(InstanceKey key)
    {
        var row = await context.One<HostRow>(HostSql + " WHERE host_key=@id AND cluster_id=@cluster" + context.RowLock,
            new { id = RecordKey.Host(context.Cluster, key), cluster = context.Cluster });
        return row?.Map();
    }

    /// <summary>读取命名空间中的候选实例。指定服务时额外限定分组和服务名，保留尚未清理的过期行供上层判断。</summary>
    public async Task<List<Instance>> List(string ns, ServiceKey? service)
    {
        var sql = HostSql + " WHERE cluster_id=@cluster AND ns=@ns";
        if (service.HasValue) sql += " AND grp=@grp AND service_name=@serviceName";
        var rows = await context.Query<HostRow>(sql,
            new { cluster = context.Cluster, ns, grp = service?.GroupName, serviceName = service?.ServiceName });
        return rows.Select(r => r.Map()).ToList();
    }

    /// <summary>按实例键插入或更新。身份字段固定，只替换可变属性、元数据和心跳时间。</summary>
    public async Task Save(Instance host)
    {
        var values = new
        {
            id = RecordKey.Host(context.Cluster, host.Identity()), cluster = context.Cluster,
            ns = host.NamespaceId, grp = host.GroupName,
            host.ServiceName, host.ClusterName, host.Ip, host.Port, host.Weight,
            enabled = host.Enabled ? 1 : 0, healthy = host.Healthy ? 1 : 0, ephemeral = host.Ephemeral ? 1 : 0,
            metadata = JsonSerializer.Serialize(host.Metadata), host.LastBeat
        };
        // MySQL 的 affected rows 选项可将未改变的 UPDATE 报为 0，使用原生冲突处理。
        const string update = "weight=@Weight,enabled=@enabled,healthy=@healthy,ephemeral=@ephemeral,metadata=@metadata,last_beat=@LastBeat";
        var clause = context.Dialect.Engine == Engine.MySQL ? " ON DUPLICATE KEY UPDATE " : " ON CONFLICT(host_key) DO UPDATE SET ";
        await context.Execute("""
            INSERT INTO orbit_hosts(host_key,cluster_id,ns,grp,service_name,zone_name,ip,port,
                weight,enabled,healthy,ephemeral,metadata,last_beat)
            VALUES(@id,@cluster,@ns,@grp,@ServiceName,@ClusterName,@Ip,@Port,
                @Weight,@enabled,@healthy,@ephemeral,@metadata,@LastBeat)
            """ + clause + update, values);
    }

    /// <summary>删除当前服务端集群中的指定实例。注销审计由调用方在同一事务内写入。</summary>
    public Task Remove(InstanceKey key) => context.Execute(
        "DELETE FROM orbit_hosts WHERE host_key=@id AND cluster_id=@cluster",
        new { id = RecordKey.Host(context.Cluster, key), cluster = context.Cluster });

    /// <summary>删除最后心跳不晚于指定时刻的临时实例，持久实例不参与清理。</summary>
    public Task RemoveExpired(long cutoff) =>
        context.Execute("DELETE FROM orbit_hosts WHERE cluster_id=@cluster AND ephemeral=1 AND last_beat<=@cutoff",
            new { cluster = context.Cluster, cutoff });
}
