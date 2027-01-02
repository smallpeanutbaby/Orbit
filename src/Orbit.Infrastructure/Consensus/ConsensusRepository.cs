using System.Data.Common;
using Dapper;
using Npgsql;
using Orbit.Application.Clusters;
using Orbit.Domain.Clusters;
using Orbit.Domain.Common;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Consensus;

/// <summary>绑定逻辑集群、共识组和主库身份。确认号与业务数据原子提交，恢复时保留来源身份以校验交接。</summary>
internal static class ConsensusRepository
{
    // 首次接入需先停同集群的旧节点。已有绑定不可因某个入口漏配地址而退回普通写入。
    internal static async Task Bind(DbConnection db, DbTransaction? tx, SqlDialect dialect,
        string cluster, string? group)
    {
        var previous = await db.ExecuteScalarAsync<string>(
            "SELECT quorum_id FROM orbit_fences WHERE cluster_id=@cluster", new { cluster }, tx);
        if (previous == group) return;
        if (previous is not null || group is null)
            throw new InvalidOperationException("目标数据库已绑定其他共识组，请核对 etcd 配置。");
        var now = await db.ExecuteScalarAsync<long>(dialect.Clock, transaction: tx);
        if (await db.ExecuteScalarAsync<int>(SqlDialect.Exists("""
                SELECT 1 FROM orbit_nodes WHERE cluster_id=@cluster AND last_seen>0 AND last_seen+timeout_ms>@now
                """), new { cluster, now }, tx) != 0)
            throw new InvalidOperationException("首次启用共识前请停止本集群已有的节点。");
        await db.ExecuteAsync("""
            INSERT INTO orbit_fences(cluster_id,quorum_id,owner_id,confirmed) VALUES(@cluster,@group,@owner,0)
            """, new { cluster, group, owner = Guid.NewGuid().ToString("N") }, tx);
    }

    // 绑定了共识组时 1-COUNT(*) 为零，除法出错，同一次发送的提交不会执行。
    private const string Unbound = "SELECT 1/(1-COUNT(*)) FROM orbit_fences WHERE cluster_id=@cluster";

    /// <summary>
    /// 没有配置共识的入口在 PostgreSQL 上提交时，把记下的写入、绑定检查和提交合成一次往返。
    /// 返回 false 表示不适用，由调用方逐步确认和提交。
    /// </summary>
    internal static async Task<bool> TryCommit(SqlSessionContext context, IWriteConsensus consensus)
    {
        if (consensus.Group is not null || context.Dialect.Engine != Engine.PostgreSQL) return false;
        try { await context.Commit(Unbound); }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.DivisionByZero) { throw EtcdGateway.Unavailable(); }
        return true;
    }

    internal static Task<WriteFence?> Read(SqlSessionContext context) => context.One<WriteFence>($"""
        SELECT quorum_id AS QuorumId,owner_id AS OwnerId,confirmed AS Confirmed
        FROM orbit_fences{context.UpdateHint} WHERE cluster_id=@cluster
        """ + context.RowLock, new { cluster = context.Cluster });

    // 任何入口都要检查目标库的绑定，包含跨集群管理、服务账号、实例心跳和节点维护。
    internal static async Task Confirm(SqlSessionContext context, IWriteConsensus consensus, CancellationToken ct,
        string? successor = null, long ready = long.MaxValue)
    {
        // 未配置共识的普通入口也需核对目标集群。没有绑定时避免 SQL Server 在空表上持有全范围更新锁。
        if (consensus.Group is null)
        {
            var bound = await context.Scalar<string>("SELECT quorum_id FROM orbit_fences WHERE cluster_id=@cluster",
                new { cluster = context.Cluster });
            if (bound is not null) throw EtcdGateway.Unavailable();
            return;
        }
        var current = await Read(context);
        if (current is null) return;
        var next = await consensus.Confirm(context.Cluster, current, successor ?? current.OwnerId, ct, ready);
        var changed = await context.Execute("""
            UPDATE orbit_fences SET owner_id=@OwnerId, confirmed=@Confirmed
            WHERE cluster_id=@cluster AND confirmed=@previous AND owner_id=@holder
            """, new { cluster = context.Cluster, next.OwnerId, next.Confirmed,
                previous = current.Confirmed, holder = current.OwnerId });
        if (changed != 1) throw new Fault(ErrorCode.WriteNotConfirmed, "写入权已变化，请刷新后再操作。");
    }
}
