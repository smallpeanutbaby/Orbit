using System.Data.Common;
using Dapper;
using Orbit.Application.Clusters;
using Orbit.Domain.Common;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Schema;

/// <summary>记录部署时使用的审批开关与活动密钥指纹，防止旧节点或其他入口按不同策略发布配置。</summary>
internal static class ClusterProfile
{
    internal static string Signature(bool review, ConfigProtection protection) =>
        (review ? "review/" : "direct/") + protection.Marker;

    internal static async Task CheckStartup(DbConnection db, DbTransaction? tx, Deployment server, string policy, SqlDialect sql)
    {
        var cluster = server.ClusterId;
        var current = await db.ExecuteScalarAsync<string>(
            "SELECT release_policy FROM orbit_profiles WHERE cluster_id=@cluster", new { cluster }, tx);
        if (server.Standalone || current is null || current == policy) return;
        var now = await db.ExecuteScalarAsync<long>(sql.Clock, transaction: tx);
        var live = await db.ExecuteScalarAsync<int>(SqlDialect.Exists("""
            SELECT 1 FROM orbit_nodes WHERE cluster_id=@cluster AND last_seen>0 AND last_seen+timeout_ms>@now
            """), new { cluster, now }, tx);
        if (live == 1) throw new InvalidOperationException("变更审批策略或活动密钥前请停止目标集群全部节点。");
    }

    internal static async Task Record(DbConnection db, DbTransaction? tx, string cluster, string policy, SqlDialect sql)
    {
        var statement = sql.Upsert("INSERT INTO orbit_profiles(cluster_id,release_policy) VALUES(@cluster,@policy)",
            "orbit_profiles", "cluster_id", "cluster_id=@cluster", "release_policy=@policy");
        await db.ExecuteAsync(statement, new { cluster, policy }, tx);
    }

    // 取锁后再验证目标集群的策略，防止无审批的入口对开启审批的目标执行直接写入。
    internal static async Task VerifyWrite(SqlSessionContext context, Deployment server)
    {
        var signature = await context.Scalar<string>("SELECT release_policy FROM orbit_profiles WHERE cluster_id=@cluster",
            new { cluster = context.Cluster });
        if (signature is null) throw new Fault(ErrorCode.ClusterNotFound, "目标集群尚未登记发布策略。");
        if (signature != Signature(server.RequireApproval, context.Protection))
            throw new Fault(ErrorCode.ClusterMismatch, "目标集群的发布策略或活动密钥不同，请通过匹配的节点操作。");
    }
}
