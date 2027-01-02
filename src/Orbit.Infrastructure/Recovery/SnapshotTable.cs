namespace Orbit.Infrastructure.Recovery;

/// <summary>备份格式固定字段及顺序。恢复绝不执行快照提供的 SQL、表名或列名。</summary>
/// <param name="Name">表名。</param>
/// <param name="Fields">当前格式的列。</param>
/// <param name="Identity">自增主键列。</param>
/// <param name="Since">从哪一版格式开始包含此表。</param>
/// <param name="Added">后来追加在末尾的列和首次包含它的格式，旧快照中没有。</param>
internal sealed record SnapshotTable(string Name, string Fields, string? Identity = null, int Since = 1, params (string Field, int Since)[] Added)
{
    /// <summary>新快照使用的格式。读取时兼容此前的全部格式。</summary>
    internal const int CurrentFormat = 5;

    // 身份、配置和持久实例属于业务数据。节点、临时心跳与互斥锁由新进程重建。
    internal static readonly SnapshotTable[] Durable =
    [
        new("orbit_fences", "cluster_id,quorum_id,owner_id,confirmed", Since: 2),
        new("orbit_applications", "cluster_id,ns,app_code,profile", Since: 2),
        new("orbit_quotas", "cluster_id,ns,max_keys,max_bytes,used_keys,used_bytes", Since: 2),
        new("orbit_spaces", "cluster_id,ns,description"),
        new("orbit_hosts", "host_key,cluster_id,ns,grp,service_name,zone_name,ip,port,weight,enabled,healthy,ephemeral,metadata,last_beat"),
        new("orbit_services", "record_key,cluster_id,ns,grp,service_name,protect_threshold,description", Since: 3),
        new("orbit_overrides", "record_key,cluster_id,ns,grp,service_name,zone_name,ip,port,profile,actor,updated_at", Since: 5),
        new("orbit_runtime", "cluster_id,node_id,content,revision,updated_at,actor", Since: 5),
        new("orbit_versions", "revision,record_key,cluster_id,ns,grp,data_id,kind,content,modified,digest,live", "revision"),
        new("orbit_descriptions", "record_key,cluster_id,ns,grp,data_id,description", Since: 4),
        new("orbit_events", "event_id,cluster_id,ns,event_name,target,actor,created_at,node_id", "event_id"),
        new("orbit_accounts", "cluster_id,username,token_hash,stamp,profile"),
        new("orbit_roles", "cluster_id,role_name,stamp,profile", Since: 4),
        new("orbit_releases", "release_id,record_key,cluster_id,ns,grp,data_id,kind,content,digest,baseline,percentage,state,author,reviewer,created_at,updated_at,targets,priority", "release_id", 1, ("targets", 3), ("priority", 4))
    ];

    /// <summary>以双精度小数保存的列，其余数值列都是整数。</summary>
    internal static bool IsDecimal(string field) => field is "weight" or "protect_threshold";

    /// <summary>指定格式的快照中每行的列。</summary>
    internal string FieldsIn(int format) =>
        string.Join(',', Fields.Split(',').Where(field => !Array.Exists(Added, added => added.Field == field && format < added.Since)));
}
