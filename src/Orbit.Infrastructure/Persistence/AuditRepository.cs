using Dapper;
using Orbit.Domain.Auditing;
using Orbit.Infrastructure.Database;

namespace Orbit.Infrastructure.Persistence;

/// <summary>管理操作审计。跨集群管理时，事件属于目标集群，来源是实际接收请求的节点。</summary>
internal sealed class AuditRepository(SqlSessionContext context, string sourceNode)
{
    /// <summary>随业务变更写入动作、目标标识、操作者角色和入口节点，不保存配置正文。</summary>
    public Task Append(string ns, string action, string target, string actor, long now) => Append(ns, [new(action, target, actor)], now);

    /// <summary>按顺序写入同一空间的多条审计，共用一条语句。</summary>
    public async Task Append(string ns, IReadOnlyCollection<AuditItem> items, long now)
    {
        if (items.Count == 0) return;
        // 订阅用最大编号判断有无新提交。账号和节点管理也写入 public，必须先取得空间锁，
        // 否则较小的编号可能晚于较大的编号提交，使同一空间的业务变更被漏掉。
        await context.LockScope(ns);
        await context.Insert("orbit_events(cluster_id,ns,event_name,target,actor,created_at,node_id)",
            items.Select(item => new object[] { context.Cluster, ns, item.Action, item.Target, item.Actor, now, sourceNode }));
    }

    /// <summary>逐个空间取最大编号，每个都只需读取索引末端，与审计总量无关。</summary>
    public async Task<Dictionary<string, long>> Latest(string[] namespaces)
    {
        var latest = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var batch in namespaces.Chunk(100))
        {
            var args = new DynamicParameters(new { cluster = context.Cluster });
            var query = string.Join(" UNION ALL ", batch.Select((ns, i) =>
            {
                args.Add($"ns{i}", ns);
                return $"SELECT {i} AS Slot,MAX(event_id) AS Id FROM orbit_events WHERE cluster_id=@cluster AND ns=@ns{i}";
            }));
            foreach (var (slot, id) in await context.Query<(int Slot, long? Id)>(query, args))
                if (id is { } value) latest[batch[slot]] = value;
        }
        return latest;
    }

    /// <summary>同一集群的编号按提交顺序递增，上一轮之后的事件都排在索引末端，只需读取新增的部分。</summary>
    public async Task<Dictionary<string, long>> FirstTimes(string[] namespaces, long after)
    {
        var times = new Dictionary<string, long>(StringComparer.Ordinal);
        var match = context.Dialect.Engine == Engine.PostgreSQL ? "=ANY(@batch)" : " IN @batch";
        foreach (var batch in namespaces.Chunk(500))
            foreach (var (ns, time) in await context.Query<(string Ns, long Time)>($"""
                SELECT ns AS Ns,MIN(created_at) AS Time FROM orbit_events
                WHERE cluster_id=@cluster AND ns{match} AND event_id>@after GROUP BY ns
                """, new { cluster = context.Cluster, batch, after }))
                times[ns] = time;
        return times;
    }

    /// <summary>读取各空间的最后一次变更。先从索引末端取得编号，再按主键读取时间。</summary>
    public async Task<Dictionary<string, ChangeMark>> Last(string[] namespaces)
    {
        var last = new Dictionary<string, ChangeMark>(StringComparer.Ordinal);
        foreach (var batch in namespaces.Chunk(100))
        {
            var args = new DynamicParameters(new { cluster = context.Cluster });
            var query = string.Join(" UNION ALL ", batch.Select((ns, i) =>
            {
                args.Add($"ns{i}", ns);
                return $"SELECT {i} AS Slot,event_id AS Id,created_at AS Time FROM orbit_events " +
                    $"WHERE event_id=(SELECT MAX(event_id) FROM orbit_events WHERE cluster_id=@cluster AND ns=@ns{i})";
            }));
            foreach (var (slot, id, time) in await context.Query<(int Slot, long Id, long Time)>(query, args))
                last[batch[slot]] = new(id, time);
        }
        return last;
    }

    /// <summary>
    /// 读取各空间在指定变更之后的变更。编号在同一空间内按提交顺序递增，不会漏掉较晚提交的记录。
    /// 一并读取指定的变更，它已经不存在或时间不同时，该空间对应空值。时间为零时只使用编号，不核对。
    /// </summary>
    public async Task<Dictionary<string, List<CommittedChange>?>> Since(IReadOnlyDictionary<string, ChangeMark> marks)
    {
        var changes = new Dictionary<string, List<CommittedChange>?>(StringComparer.Ordinal);
        foreach (var batch in marks.Chunk(100))
        {
            var args = new DynamicParameters(new { cluster = context.Cluster });
            var query = string.Join(" UNION ALL ", batch.Select((item, i) =>
            {
                args.Add($"ns{i}", item.Key);
                args.Add($"after{i}", item.Value.Id);
                return $"SELECT {i} AS Slot,event_id AS Id,created_at AS Time,event_name AS Action,target AS Target,actor AS Actor FROM orbit_events " +
                    $"WHERE cluster_id=@cluster AND ns=@ns{i} AND event_id>=@after{i}";
            }));
            var rows = (await context.Query<(int Slot, long Id, long Time, string Action, string Target, string Actor)>(query, args)).ToLookup(row => row.Slot);
            for (var i = 0; i < batch.Length; i++)
            {
                var (ns, mark) = batch[i];
                changes[ns] = mark.Time == 0 || rows[i].Any(row => row.Id == mark.Id && row.Time == mark.Time)
                    ? [.. rows[i].Where(row => row.Id > mark.Id).Select(row => new CommittedChange(ns, row.Action, row.Target, row.Time, row.Actor))] : null;
            }
        }
        return changes;
    }

    /// <summary>读取编号大于 after、时间晚于 since 的变更，返回每个目标最近一次变更的时间。</summary>
    public async Task<Dictionary<string, long>> Times(string ns, long after, long since)
    {
        var times = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (target, time) in await context.Query<(string Target, long Time)>("""
            SELECT target AS Target,created_at AS Time FROM orbit_events
            WHERE cluster_id=@cluster AND ns=@ns AND event_id>@after AND created_at>@since
            """, new { cluster = context.Cluster, ns, after, since }))
            if (time > times.GetValueOrDefault(target)) times[target] = time;
        return times;
    }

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
