using Dapper;
using Orbit.Application.Naming;
using System.Text.Json;
using Orbit.Domain.Naming;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Persistence;

/// <summary>实例仓储只读写存储状态，实例是否过期、是否可用由上层判断。</summary>
internal sealed class InstanceRepository(SqlSessionContext context)
{
    // zone_name 表示实例所属的服务集群，cluster_id 则限定服务端的数据范围。
    internal const string HostSql = """
        SELECT ns AS NamespaceId,grp AS GroupName,service_name AS ServiceName,zone_name AS ClusterName,
        ip,port,weight,enabled,healthy,ephemeral,metadata,last_beat AS LastBeat FROM orbit_hosts
        """;

    /// <summary>先在数据库限定授权、分组及租约，再对服务名去重、计数和分页。</summary>
    public async Task<ServicePage> Services(ServiceFilter filter, long cutoff)
    {
        var names = filter.AllowedNames();
        if (names is { Length: 0 }) return new(0, []);
        // PostgreSQL 驱动将数组作为单个参数，其余驱动由 Dapper 展开为独立参数。
        var allowed = names is null ? "" : context.Dialect.Engine == Engine.PostgreSQL
            ? " AND service_name=ANY(@names)" : " AND service_name IN @names";
        // 只保存了设置、还没有实例的服务也要列出，否则保存之后无法再找到它。
        var source = $"""
             FROM (SELECT service_name FROM orbit_hosts WHERE cluster_id=@cluster AND ns=@ns AND grp=@grp
             AND (ephemeral=0 OR last_beat>@cutoff){allowed}
             UNION SELECT service_name FROM orbit_services WHERE cluster_id=@cluster AND ns=@ns AND grp=@grp{allowed}) known
            """;
        var args = new
        {
            cluster = context.Cluster, ns = filter.NamespaceId, grp = filter.Group, names, cutoff,
            take = filter.PageSize, skip = (filter.Page - 1) * filter.PageSize
        };
        var total = await context.Scalar<int>("SELECT COUNT(*)" + source, args);
        if (args.skip >= total) return new(total, []);
        var items = await context.Query<string>("SELECT service_name" + source +
            " ORDER BY service_name" + context.Dialect.Page("@take", "@skip"), args);
        return new(total, items);
    }

    /// <summary>按完整身份查询实例。写事务中锁定已有行，防止心跳与人工修改相互覆盖。</summary>
    public async Task<Instance?> Find(InstanceKey key)
    {
        var row = await context.One<HostRow>(HostSql + context.UpdateHint +
            $" WHERE host_key={context.Dialect.Key("@id")} AND cluster_id=@cluster" + context.RowLock,
            new { id = RecordKey.Host(context.Cluster, key), cluster = context.Cluster });
        return row?.Map();
    }

    /// <summary>
    /// 在写事务中锁定并读取一批实例。一律按主键从小到大加锁，同时锁定多行的事务不会互相等待。
    /// free 为真时跳过被其他事务锁住的行，从不等待。
    /// </summary>
    public async Task<List<Instance>> Lock(IReadOnlyCollection<InstanceKey> keys, bool free = false)
    {
        if (context.Take<Locked>(keys) is { } locked)
        {
            if (locked.Overrides is not null) _overrides = (keys, locked.Overrides);
            return locked.Hosts.ConvertAll(row => row.Map());
        }
        var ids = keys.Select(key => RecordKey.Host(context.Cluster, key)).ToArray();
        return ids.Length == 0 ? [] : (await Lock(ids, free)).ConvertAll(row => row.Map());
    }

    /// <summary>与事务的开头一起锁定并读取实例，由 <see cref="Lock(IReadOnlyCollection{InstanceKey}, bool)"/> 取得结果。</summary>
    /// <remarks>续约不需要运维设置，其余写入把它们一起读出，不增加往返。</remarks>
    internal static EarlyQuery Early(SqlSessionContext context, InstanceKey[] keys, bool free = false) => new(keys,
        LockSql(context, free) + (free ? "" : "; " + OverrideRepository.ByKeys(context)),
        new { ids = keys.Select(key => RecordKey.Host(context.Cluster, key)).ToArray() },
        async results => new Locked((await results.ReadAsync<HostRow>()).AsList(),
            free ? null : [.. (await results.ReadAsync<OverrideRow>()).Select(row => row.Map())]));

    private sealed record Locked(List<HostRow> Hosts, List<InstanceOverride>? Overrides);

    private (object Keys, List<InstanceOverride> Items)? _overrides;

    /// <summary>取得与实例一起读出的运维设置，没有时返回空。</summary>
    internal List<InstanceOverride>? TakeOverrides(IReadOnlyCollection<InstanceKey> keys)
    {
        if (_overrides is not { } found || !ReferenceEquals(found.Keys, keys)) return null;
        _overrides = null;
        return found.Items;
    }

    // 主键已经包含集群。条件只含主键，避免数据库改用集群或到期时间的索引，锁住无关的行。
    private static string LockSql(SqlSessionContext context, bool free) =>
        HostSql + (free ? context.Dialect.FreeHint : context.UpdateHint) + " WHERE host_key" + context.Dialect.AnyKey("@ids") +
        " ORDER BY host_key" + (free ? context.Dialect.ForUpdateFree : context.RowLock);

    private Task<List<HostRow>> Lock(string[] ids, bool free = false) => context.Query<HostRow>(LockSql(context, free), new { ids });

    /// <summary>读取命名空间中的候选实例。指定服务时额外限定分组和服务名，保留尚未清理的过期行供上层判断。</summary>
    public async Task<List<Instance>> List(string ns, ServiceKey? service)
    {
        var sql = HostSql + " WHERE cluster_id=@cluster AND ns=@ns";
        if (service.HasValue) sql += " AND grp=@grp AND service_name=@serviceName";
        var rows = await context.Query<HostRow>(sql,
            new { cluster = context.Cluster, ns, grp = service?.GroupName, serviceName = service?.ServiceName });
        return rows.Select(r => r.Map()).ToList();
    }

    /// <summary>列出命名空间内有实例记录的全部服务。</summary>
    public Task<List<ServiceKey>> Names(string ns) => context.Query<ServiceKey>("""
        SELECT DISTINCT ns AS NamespaceId,grp AS GroupName,service_name AS ServiceName FROM orbit_hosts WHERE cluster_id=@cluster AND ns=@ns
        """, new { cluster = context.Cluster, ns });

    /// <summary>列出保存过实例、运维设置或服务设置的命名空间。</summary>
    public Task<List<string>> Namespaces() => context.Query<string>("""
        SELECT ns FROM orbit_hosts WHERE cluster_id=@cluster UNION SELECT ns FROM orbit_overrides WHERE cluster_id=@cluster
        UNION SELECT ns FROM orbit_services WHERE cluster_id=@cluster
        """, new { cluster = context.Cluster });

    /// <summary>查找最后心跳不晚于 cutoff 且不晚于 limit 的临时实例，返回它们的最后心跳。</summary>
    public async Task<Dictionary<InstanceKey, long>> Silent(long cutoff, long limit) =>
        (await context.Query<(string Ns, string Grp, string Service, string Zone, string Ip, int Port, long Beat)>("""
            SELECT ns AS Ns,grp AS Grp,service_name AS Service,zone_name AS Zone,ip AS Ip,port AS Port,last_beat AS Beat
            FROM orbit_hosts WHERE cluster_id=@cluster AND ephemeral=1 AND last_beat<=@cutoff
            """, new { cluster = context.Cluster, cutoff = Math.Min(cutoff, limit) }))
        .ToDictionary(row => new InstanceKey(new(row.Ns, row.Grp, row.Service), row.Zone, row.Ip, row.Port), row => row.Beat);

    /// <summary>一次读取同一分组内多个服务的实例，供订阅循环成批刷新。</summary>
    public async Task<List<Instance>> List(string ns, string group, string[] services)
    {
        var filter = context.Dialect.Engine == Engine.PostgreSQL ? "=ANY(@services)" : " IN @services";
        var rows = await context.Query<HostRow>(HostSql + " WHERE cluster_id=@cluster AND ns=@ns AND grp=@group AND service_name" + filter,
            new { cluster = context.Cluster, ns, group, services });
        return rows.Select(r => r.Map()).ToList();
    }

    /// <summary>读取同一分组内服务名以指定内容开头的实例，供按模式订阅使用。</summary>
    public async Task<List<Instance>> ListByPrefix(string ns, string group, string prefix)
    {
        var filter = prefix.Length == 0 ? "" : " AND " + SqlDialect.StartsWith("service_name", "@prefix");
        var rows = await context.Query<HostRow>(HostSql + " WHERE cluster_id=@cluster AND ns=@ns AND grp=@group" + filter,
            new { cluster = context.Cluster, ns, group, prefix = SqlDialect.Prefix(prefix) });
        return rows.Select(r => r.Map()).ToList();
    }

    /// <summary>成批插入还没有记录的实例。</summary>
    public Task Add(IReadOnlyCollection<Instance> hosts) => context.Insert("""
        orbit_hosts(host_key,cluster_id,ns,grp,service_name,zone_name,ip,port,
            weight,enabled,healthy,ephemeral,metadata,last_beat)
        """, hosts.Select(host => new object[]
        {
            RecordKey.Host(context.Cluster, host.Identity()), context.Cluster, host.NamespaceId, host.GroupName,
            host.ServiceName, host.ClusterName, host.Ip, host.Port, host.Weight, host.Enabled ? 1 : 0, host.Healthy ? 1 : 0,
            host.Ephemeral ? 1 : 0, JsonSerializer.Serialize(host.Metadata), host.LastBeat
        }));

    /// <summary>按实例键插入或更新。身份字段固定，只替换可变属性、元数据和心跳时间。</summary>
    public async Task Save(Instance host)
    {
        // MySQL 的 affected rows 选项可将未改变的 UPDATE 报为 0，使用原生冲突处理。
        const string update = "weight=@Weight,enabled=@enabled,healthy=@healthy,ephemeral=@ephemeral,metadata=@metadata,last_beat=@LastBeat";
        var sql = context.Dialect.Upsert("""
            INSERT INTO orbit_hosts(host_key,cluster_id,ns,grp,service_name,zone_name,ip,port,
                weight,enabled,healthy,ephemeral,metadata,last_beat)
            VALUES(@id,@cluster,@ns,@grp,@ServiceName,@ClusterName,@Ip,@Port,
                @Weight,@enabled,@healthy,@ephemeral,@metadata,@LastBeat)
            """, "orbit_hosts", "host_key", "host_key=@id", update);
        await context.Post(sql, ("id", RecordKey.Host(context.Cluster, host.Identity())), ("cluster", context.Cluster),
            ("ns", host.NamespaceId), ("grp", host.GroupName), ("ServiceName", host.ServiceName), ("ClusterName", host.ClusterName),
            ("Ip", host.Ip), ("Port", host.Port), ("Weight", host.Weight), ("enabled", host.Enabled ? 1 : 0),
            ("healthy", host.Healthy ? 1 : 0), ("ephemeral", host.Ephemeral ? 1 : 0),
            ("metadata", JsonSerializer.Serialize(host.Metadata)), ("LastBeat", host.LastBeat));
    }

    /// <summary>删除当前服务端集群中的指定实例。注销审计由调用方在同一事务内写入。</summary>
    public async Task Remove(IReadOnlyCollection<InstanceKey> keys)
    {
        var ids = keys.Select(key => RecordKey.Host(context.Cluster, key)).ToArray();
        if (ids.Length > 0) await Delete(ids);
    }

    /// <summary>更新已经锁定的实例的心跳。等待行锁时其他节点可能已经续约，不能把较新的时间改早。</summary>
    public async Task Renew(IReadOnlyCollection<InstanceKey> keys, long now, string? connection)
    {
        var ids = keys.Select(key => RecordKey.Host(context.Cluster, key)).ToArray();
        if (ids.Length == 0) return;
        if (connection is null) await Update(ids, Beat + ",healthy=1", now);
        else await Update(ids, Beat + ",healthy=1,connection_id=@connection", now, ("connection", connection));
    }

    /// <summary>读取实例正在使用的连接。没有保持过连接的实例不返回。</summary>
    public async Task<Dictionary<InstanceKey, string>> Connections(IReadOnlyCollection<InstanceKey> keys)
    {
        var ids = keys.ToDictionary(key => RecordKey.Host(context.Cluster, key));
        if (ids.Count == 0) return [];
        return (await context.Query<(string Id, string Connection)>(
                "SELECT host_key AS Id,connection_id AS Connection FROM orbit_hosts WHERE connection_id IS NOT NULL AND host_key" +
                context.Dialect.AnyKey("@ids"), new { ids = ids.Keys.ToArray() }))
            .ToDictionary(row => ids[row.Id.Trim()], row => row.Connection);
    }

    // 批量更新和删除只能访问已经锁定的行，否则会与其他事务互相等待。
    private Task Update(string[] ids, string set, long now, params (string, object?)[] values) => context.Post(
        context.Dialect.Update("orbit_hosts", set) + " WHERE host_key" + context.Dialect.AnyKey("@ids"), [("ids", ids), ("now", now), .. values]);

    private Task Delete(string[] ids) => context.Post(
        context.Dialect.Delete("orbit_hosts") + " WHERE host_key" + context.Dialect.AnyKey("@ids"), ("ids", ids));

    private const string Beat = "last_beat=CASE WHEN last_beat<@now THEN @now ELSE last_beat END";

    /// <summary>让最后心跳晚于 since 的临时实例从 now 开始重新计算租约。</summary>
    public async Task Resume(long since, long now)
    {
        // 与清理相同，先不加锁查出候选，再只按主键更新，避免与心跳互相等待。
        var keys = await context.Query<string>(
            "SELECT host_key FROM orbit_hosts WHERE cluster_id=@cluster AND ephemeral=1 AND last_beat>@since AND last_beat<@now ORDER BY host_key",
            new { cluster = context.Cluster, since, now });
        foreach (var ids in keys.Chunk(500))
        {
            await Lock(ids);
            await Update(ids, Beat, now);
        }
    }

    /// <summary>删除最后心跳不晚于指定时刻的临时实例，持久实例不参与清理。</summary>
    public async Task RemoveExpired(long cutoff)
    {
        // 直接按到期时间删除会先锁索引再锁数据行，还会锁住相邻的正常实例。心跳的加锁顺序相反，两者会死锁。
        // 因此先不加锁查出候选，再像心跳一样从主键开始锁定，取得锁后重新确认仍然过期。
        var keys = await context.Query<string>(
            "SELECT host_key FROM orbit_hosts WHERE cluster_id=@cluster AND ephemeral=1 AND last_beat<=@cutoff ORDER BY host_key",
            new { cluster = context.Cluster, cutoff });
        foreach (var ids in keys.Chunk(500))
        {
            var expired = (await Lock(ids)).Select(row => row.Map()).Where(host => host.Ephemeral && host.LastBeat <= cutoff)
                .Select(host => RecordKey.Host(context.Cluster, host.Identity())).ToArray();
            if (expired.Length > 0) await Delete(expired);
        }
    }
}
