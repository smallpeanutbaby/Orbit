using Orbit.Domain.Configuration;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Persistence;

/// <summary>限额空间存储事务计数。无限额空间仅在管理员查看或启用配额时分批计算明文大小。</summary>
internal sealed class QuotaRepository(SqlSessionContext context)
{
    /// <summary>查询命名空间的配额，参数为 cluster 和 ns。</summary>
    internal const string Select = """
        SELECT ns AS NamespaceId,max_keys AS MaxKeys,max_bytes AS MaxBytes,used_keys AS UsedKeys,used_bytes AS UsedBytes
        FROM orbit_quotas WHERE cluster_id=@cluster AND ns=@ns
        """;

    internal Task<ConfigQuota?> Find(string ns) => context.One<ConfigQuota>(Select, new { cluster = context.Cluster, ns });

    internal async Task<ConfigQuota> Measure(string ns)
    {
        if (await Find(ns) is { } quota) return quota;
        var measured = new ConfigQuota(ns, 0, 0, 0, 0);
        var versions = new ConfigRepository(context);
        var sql = ConfigRepository.Versions + " AND ns=@ns AND live=1 AND revision>@after ORDER BY revision"
            + context.Dialect.Page("32");
        long after = 0;
        while (true)
        {
            var rows = await context.Query<VersionRow>(sql, new { cluster = context.Cluster, ns, after });
            foreach (var row in rows)
            {
                measured = measured.Replace(null, versions.Read(row).Content);
                after = row.Revision;
            }
            if (rows.Count < 32) return measured;
        }
    }

    internal Task Save(ConfigQuota quota)
    {
        if (quota.MaxBytes == 0 && quota.MaxKeys == 0) return Remove(quota.NamespaceId);
        var sql = context.Dialect.Upsert("""
            INSERT INTO orbit_quotas(cluster_id,ns,max_keys,max_bytes,used_keys,used_bytes)
            VALUES(@cluster,@NamespaceId,@MaxKeys,@MaxBytes,@UsedKeys,@UsedBytes)
            """, "orbit_quotas", "cluster_id,ns", "cluster_id=@cluster AND ns=@NamespaceId",
            "max_keys=@MaxKeys,max_bytes=@MaxBytes,used_keys=@UsedKeys,used_bytes=@UsedBytes");
        return context.Post(sql, ("cluster", context.Cluster), ("NamespaceId", quota.NamespaceId), ("MaxKeys", quota.MaxKeys),
            ("MaxBytes", quota.MaxBytes), ("UsedKeys", quota.UsedKeys), ("UsedBytes", quota.UsedBytes));
    }

    internal Task Remove(string ns) => context.Execute(
        "DELETE FROM orbit_quotas WHERE cluster_id=@cluster AND ns=@ns", new { cluster = context.Cluster, ns });
}
