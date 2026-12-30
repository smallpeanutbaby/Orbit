namespace Orbit.Infrastructure.Recovery;

/// <summary>备份格式固定字段及顺序。恢复绝不执行快照提供的 SQL、表名或列名。</summary>
internal sealed record SnapshotTable(string Name, string Fields, string? Identity = null)
{
    // 身份、配置和持久实例属于业务数据。节点、临时心跳与互斥锁由新进程重建。
    internal static readonly SnapshotTable[] Durable =
    [
        new("orbit_fences", "cluster_id,quorum_id,owner_id,confirmed"),
        new("orbit_applications", "cluster_id,ns,app_code,profile"),
        new("orbit_quotas", "cluster_id,ns,max_keys,max_bytes,used_keys,used_bytes"),
        new("orbit_spaces", "cluster_id,ns,description"),
        new("orbit_hosts", "host_key,cluster_id,ns,grp,service_name,zone_name,ip,port,weight,enabled,healthy,ephemeral,metadata,last_beat"),
        new("orbit_versions", "revision,record_key,cluster_id,ns,grp,data_id,kind,content,modified,digest,live", "revision"),
        new("orbit_events", "event_id,cluster_id,ns,event_name,target,actor,created_at,node_id", "event_id"),
        new("orbit_accounts", "cluster_id,username,token_hash,stamp,profile"),
        new("orbit_releases", "release_id,record_key,cluster_id,ns,grp,data_id,kind,content,digest,baseline,percentage,state,author,reviewer,created_at,updated_at", "release_id")
    ];
}
