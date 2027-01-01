using System.Data.Common;
using Dapper;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Schema;

/// <summary>第 3 步升级添加发布审批表。首次启动和活动密钥改变时，核对并重新加密当前集群的存量正文。</summary>
internal static class ReleaseSchema
{
    /// <summary>复用迁移器的排他锁。MySQL 建表会隐式提交，数据部分单独开启事务。settled 为 true 时存量已核对过。</summary>
    internal static async Task Run(DbConnection db, DbTransaction? tx, SqlDialect sql,
        ConfigProtection protection, string cluster, bool settled, CancellationToken cancel)
    {
        const string lookup = "ix_releases_lookup(cluster_id,ns,release_id)";
        const string active = "ix_releases_active(record_key,state)";
        var indexes = sql.Engine == Engine.MySQL ? $", INDEX {lookup}, INDEX {active}" : "";
        await db.ExecuteAsync(sql.CreateTable("orbit_releases", $"""
                release_id {sql.Identity}, record_key CHAR(64) NOT NULL, cluster_id VARCHAR(100) NOT NULL,
                ns VARCHAR(200) NOT NULL, grp VARCHAR(200) NOT NULL, data_id VARCHAR(200) NOT NULL,
                kind VARCHAR(20) NOT NULL, content {sql.Body}, digest VARCHAR(32) NOT NULL,
                baseline BIGINT NOT NULL, percentage INTEGER NOT NULL, state VARCHAR(20) NOT NULL,
                author VARCHAR(100) NOT NULL, reviewer VARCHAR(100), created_at BIGINT NOT NULL,
                updated_at BIGINT NOT NULL{indexes}
            """), transaction: tx);
        if (sql.Engine != Engine.MySQL)
        {
            await sql.EnsureIndex(db, tx, "orbit_releases", "ix_releases_lookup", "cluster_id,ns,release_id");
            await sql.EnsureIndex(db, tx, "orbit_releases", "ix_releases_active", "record_key,state");
        }
        await sql.AddColumn(db, tx, "orbit_releases", "targets", "TEXT");
        // 0.0.5 之前的申请没有优先级，留空时按默认值处理。
        await sql.AddColumn(db, tx, "orbit_releases", "priority", "INTEGER");
        await using var local = tx is null ? new StoreTransaction(await db.BeginTransactionAsync(cancel)) : null;
        var context = new SqlSessionContext(db, tx ?? local!.Current, sql, cluster, true, cancel, protection,
            SqlSessionContext.MaintenanceSeconds);
        if (!settled) await VerifyAndRotate(context);
        await context.Execute(sql.Step(3));
        if (local is not null) await local.CommitAsync(cancel);
    }

    /// <summary>迁移、备库恢复及提升均在调用方事务内执行，旧密钥缺失时不能提交。</summary>
    internal static async Task VerifyAndRotate(SqlSessionContext context)
    {
        await Rotate(context, releases: false);
        await Rotate(context, releases: true);
    }

    // 仅重写尚未使用活动密钥的行，每批最多 32 条。审计时间、修订号和监听结果保持不变。
    private static async Task Rotate(SqlSessionContext context, bool releases)
    {
        var table = releases ? "orbit_releases" : "orbit_versions";
        var key = releases ? "release_id" : "revision";
        var projection = releases ? "created_at AS Created,baseline,percentage,author,targets,priority" : "modified AS Created";
        var cluster = context.Cluster;
        var marker = context.Protection.Marker;
        if (marker.Length == 0)
        {
            if (await context.Scalar<int>(SqlDialect.Exists($"SELECT 1 FROM {table} WHERE cluster_id=@cluster AND digest LIKE 'g1:%'"),
                    new { cluster }) == 1)
                throw new InvalidOperationException("已有加密配置，请提供 Orbit__ConfigKeys。");
            return;
        }
        long after = 0;
        while (true)
        {
            var batch = await context.Query<ProtectedRow>($"""
                SELECT {key} AS Id,record_key AS RecordKey,kind,content,digest,{projection}
                FROM {table} WHERE cluster_id=@cluster AND {key}>@after AND content IS NOT NULL AND digest<>@marker
                ORDER BY {key}{context.Dialect.Page("32")}
                """ + context.RowLock, new { after, cluster, marker });
            foreach (var row in batch)
            {
                var binding = row.Binding();
                var plain = context.Protection.Reveal(row.Content, row.Digest, binding, migration: true);
                var cipher = context.Protection.Protect(plain, binding);
                await context.Execute($"UPDATE {table} SET content=@cipher,digest=@marker WHERE cluster_id=@cluster AND {key}=@Id",
                    new { cipher, marker, cluster, row.Id });
                after = row.Id;
            }
            if (batch.Count < 32) return;
        }
    }
}
