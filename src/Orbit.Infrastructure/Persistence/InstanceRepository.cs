using System.Globalization;
using System.Text.Json;

namespace Orbit.Infrastructure.Persistence;

internal sealed partial class SqlSession
{
    private string HostKey(InstanceKey key) => Key(cluster, key.Service.NamespaceId, key.Service.GroupName,
        key.Service.ServiceName, key.ClusterName, key.Ip, key.Port.ToString(CultureInfo.InvariantCulture));

    private const string HostSql = """
        SELECT ns AS NamespaceId,grp AS GroupName,service_name AS ServiceName,zone_name AS ClusterName,
        ip,port,weight,enabled,healthy,ephemeral,metadata,last_beat AS LastBeat FROM orbit_hosts
        """;

    public async Task<Instance?> Host(InstanceKey key)
    {
        var row = await One<HostRow>(HostSql + " WHERE host_key=@id AND cluster_id=@cluster" + RowLock,
            new { id = HostKey(key), cluster });
        return row?.Map();
    }

    public async Task<List<Instance>> Hosts(string ns, ServiceKey? service)
    {
        var sql = HostSql + " WHERE cluster_id=@cluster AND ns=@ns";
        if (service.HasValue) sql += " AND grp=@grp AND service_name=@serviceName";
        var rows = await Query<HostRow>(sql,
            new { cluster, ns, grp = service?.GroupName, serviceName = service?.ServiceName });
        return rows.Select(r => r.Map()).ToList();
    }

    public async Task SaveInstance(Instance host)
    {
        var values = new
        {
            id = HostKey(host.Identity()), cluster, ns = host.NamespaceId, grp = host.GroupName,
            host.ServiceName, host.ClusterName, host.Ip, host.Port, host.Weight,
            enabled = host.Enabled ? 1 : 0, healthy = host.Healthy ? 1 : 0, ephemeral = host.Ephemeral ? 1 : 0,
            metadata = JsonSerializer.Serialize(host.Metadata), host.LastBeat
        };
        // MySQL 的 affected rows 选项可将未改变的 UPDATE 报为 0，使用原生冲突处理。
        const string update = "weight=@Weight,enabled=@enabled,healthy=@healthy,ephemeral=@ephemeral,metadata=@metadata,last_beat=@LastBeat";
        var clause = dialect.Engine == Engine.MySQL ? " ON DUPLICATE KEY UPDATE " : " ON CONFLICT(host_key) DO UPDATE SET ";
        await Execute("""
            INSERT INTO orbit_hosts(host_key,cluster_id,ns,grp,service_name,zone_name,ip,port,
                weight,enabled,healthy,ephemeral,metadata,last_beat)
            VALUES(@id,@cluster,@ns,@grp,@ServiceName,@ClusterName,@Ip,@Port,
                @Weight,@enabled,@healthy,@ephemeral,@metadata,@LastBeat)
            """ + clause + update, values);
    }

    public Task RemoveInstance(InstanceKey key) => Execute(
        "DELETE FROM orbit_hosts WHERE host_key=@id AND cluster_id=@cluster", new { id = HostKey(key), cluster });

    private sealed class HostRow
    {
        public string NamespaceId { get; set; } = "";
        public string GroupName { get; set; } = "";
        public string ServiceName { get; set; } = "";
        public string ClusterName { get; set; } = "";
        public string Ip { get; set; } = "";
        public int Port { get; set; }
        public double Weight { get; set; }
        public int Enabled { get; set; }
        public int Healthy { get; set; }
        public int Ephemeral { get; set; }
        public string Metadata { get; set; } = "{}";
        public long LastBeat { get; set; }

        public Instance Map() => new(NamespaceId, GroupName, ServiceName, ClusterName, Ip, Port,
            Weight, Enabled == 1, Healthy == 1, Ephemeral == 1,
            JsonSerializer.Deserialize<Dictionary<string, string>>(Metadata) ?? [], LastBeat);
    }
}
