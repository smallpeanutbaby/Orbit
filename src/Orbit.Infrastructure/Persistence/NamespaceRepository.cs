using Orbit.Domain.Namespaces;
using Orbit.Infrastructure.Database;

namespace Orbit.Infrastructure.Persistence;

/// <summary>管理命名空间描述，并依据应用、配置与实例判断空间是否仍在使用。</summary>
internal sealed class NamespaceRepository(SqlSessionContext context)
{
    /// <summary>合并显式创建和由业务数据隐式产生的命名空间，优先保留管理员填写的描述。</summary>
    public async Task<List<Space>> List(long cutoff)
    {
        var spaces = await context.Query<Space>("SELECT ns AS NamespaceId,description FROM orbit_spaces WHERE cluster_id=@cluster",
            new { cluster = context.Cluster });
        // 有应用、配额、当前配置、活动申请或未过期实例才视为正在使用。历史修订和待清理的过期实例不会让旧空间重新出现。
        var used = await context.Query<string>("""
            SELECT ns FROM orbit_applications WHERE cluster_id=@cluster
            UNION SELECT ns FROM orbit_versions WHERE cluster_id=@cluster AND live=1
            UNION SELECT ns FROM orbit_releases WHERE cluster_id=@cluster AND state IN ('pending','canary')
            UNION SELECT ns FROM orbit_quotas WHERE cluster_id=@cluster
            UNION SELECT ns FROM orbit_services WHERE cluster_id=@cluster
            UNION SELECT ns FROM orbit_overrides WHERE cluster_id=@cluster
            UNION SELECT ns FROM orbit_hosts WHERE cluster_id=@cluster AND (ephemeral=0 OR last_beat>@cutoff)
            """, new { cluster = context.Cluster, cutoff });
        return spaces.Concat(used.Select(id => new Space(id, ""))).DistinctBy(s => s.NamespaceId)
            .OrderBy(s => s.NamespaceId, StringComparer.Ordinal).ToList();
    }

    /// <summary>创建命名空间或替换描述，已有业务记录继续使用原来的空间标识。</summary>
    public Task Put(Space space)
    {
        var sql = context.Dialect.Upsert("INSERT INTO orbit_spaces(cluster_id,ns,description) VALUES(@cluster,@ns,@description)",
            "orbit_spaces", "cluster_id,ns", "cluster_id=@cluster AND ns=@ns", "description=@description");
        return context.Execute(sql,
            new { cluster = context.Cluster, ns = space.NamespaceId, description = space.Description });
    }

    /// <summary>删除命名空间条目，连同服务设置、运维设置、配置历史、删除标记和已结束的申请，只保留审计。调用方须先在同一作用域锁下检查是否为空。</summary>
    public async Task Drop(string ns)
    {
        // 历史正文按空间名授权。若保留，重建同名空间后新成员能读到前一个团队的配置。
        var args = new { cluster = context.Cluster, ns };
        await context.Execute("DELETE FROM orbit_versions WHERE cluster_id=@cluster AND ns=@ns", args);
        await context.Execute("DELETE FROM orbit_descriptions WHERE cluster_id=@cluster AND ns=@ns", args);
        await context.Execute("DELETE FROM orbit_releases WHERE cluster_id=@cluster AND ns=@ns", args);
        await context.Execute("DELETE FROM orbit_services WHERE cluster_id=@cluster AND ns=@ns", args);
        await context.Execute("DELETE FROM orbit_overrides WHERE cluster_id=@cluster AND ns=@ns", args);
        await context.Execute("DELETE FROM orbit_spaces WHERE cluster_id=@cluster AND ns=@ns", args);
    }

    /// <summary>检查是否仍有应用、活动申请、生效配置、持久实例或未过期临时实例，禁用的实例也会阻止删除命名空间。</summary>
    public async Task<bool> ContainsData(string ns, long cutoff) =>
        await context.Scalar<int>("""
            SELECT CASE WHEN EXISTS(SELECT 1 FROM orbit_versions WHERE cluster_id=@cluster AND ns=@ns AND live=1)
              OR EXISTS(SELECT 1 FROM orbit_applications WHERE cluster_id=@cluster AND ns=@ns)
              OR EXISTS(SELECT 1 FROM orbit_releases WHERE cluster_id=@cluster AND ns=@ns AND state IN ('pending','canary'))
              OR EXISTS(SELECT 1 FROM orbit_hosts WHERE cluster_id=@cluster AND ns=@ns AND (ephemeral=0 OR last_beat>@cutoff))
            THEN 1 ELSE 0 END
            """, new { cluster = context.Cluster, ns, cutoff }) != 0;
}
