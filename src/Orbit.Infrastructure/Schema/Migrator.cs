using System.Text.Json;

namespace Orbit.Infrastructure.Schema;

// 启动时对数据库级别的架构变更加锁。MySQL DDL 会隐式提交，使用连接级命名锁。
internal sealed class Migrator(SqlDialect sql, Deployment server)
{
    public async Task Run(DbConnection db, CancellationToken cancel)
    {
        var mysql = sql.Engine == Engine.MySQL;
        if (sql.Engine == Engine.SQLite) await db.ExecuteAsync("PRAGMA journal_mode=WAL");
        if (mysql && await db.ExecuteScalarAsync<int>("SELECT GET_LOCK('orbit_schema_v2',30)") != 1)
            throw new TimeoutException("无法取得数据库迁移锁。");
        try
        {
            await using var tx = mysql ? null : await db.BeginTransactionAsync(cancel);
            if (sql.Engine == Engine.PostgreSQL)
                await db.ExecuteAsync("SELECT pg_advisory_xact_lock(70544282)", transaction: tx);
            await EnsureTables(db, tx);
            if (sql.Engine == Engine.SQLite) await ImportV1(db, tx!, cancel);
            await RegisterCluster(db, tx);
            if (tx is not null) await tx.CommitAsync(cancel);
        }
        finally
        {
            if (mysql) await db.ExecuteAsync("SELECT RELEASE_LOCK('orbit_schema_v2')");
        }
    }

    private async Task RegisterCluster(DbConnection db, DbTransaction? tx)
    {
        var p = new { cluster = server.ClusterId, bad = server.Lease.UnhealthyAfterMs,
            expiry = server.Lease.ExpireAfterMs, solo = server.Standalone ? 1 : 0 };
        await db.ExecuteAsync(sql.InsertOnce("""
            INSERT INTO orbit_clusters(cluster_id,unhealthy_ms,expire_ms,standalone)
            VALUES(@cluster,@bad,@expiry,@solo)
            """, "cluster_id"), p, tx);
        // 单机文件锁确保当前进程独占旧库，重启后允许调整本机的租约参数。
        if (server.Standalone)
            await db.ExecuteAsync("""
                UPDATE orbit_clusters SET unhealthy_ms=@bad,expire_ms=@expiry
                WHERE cluster_id=@cluster AND standalone=1
                """, p, tx);
        var valid = await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM orbit_clusters WHERE cluster_id=@cluster
            AND unhealthy_ms=@bad AND expire_ms=@expiry AND standalone=@solo
            """, p, tx);
        if (valid != 1) throw new InvalidOperationException(
            "当前集群的运行模式或租约超时与数据库记录不一致。请统一同一集群的设置。");
    }

    private async Task EnsureTables(DbConnection db, DbTransaction? tx)
    {
        async Task Table(string name, string fields, params (string Name, string Columns)[] indexes)
        {
            var mysql = sql.Engine == Engine.MySQL;
            if (mysql)
                foreach (var (index, columns) in indexes) fields += $", INDEX {index}({columns})";
            await db.ExecuteAsync($"CREATE TABLE IF NOT EXISTS {name} ({fields}){sql.Suffix}", transaction: tx);
            if (!mysql)
                foreach (var (index, columns) in indexes)
                    await db.ExecuteAsync($"CREATE INDEX IF NOT EXISTS {index} ON {name}({columns})", transaction: tx);
        }
        const string cluster = "cluster_id VARCHAR(100) NOT NULL";
        const string ns = "ns VARCHAR(200) NOT NULL";
        await Table("orbit_schema", "step_id INTEGER PRIMARY KEY");
        await Table("orbit_clusters", $"{cluster} PRIMARY KEY, unhealthy_ms INTEGER NOT NULL, expire_ms INTEGER NOT NULL, standalone INTEGER NOT NULL");
        await Table("orbit_guards", $"{cluster}, scope_id VARCHAR(200) NOT NULL, PRIMARY KEY(cluster_id,scope_id)");
        await Table("orbit_spaces", $"{cluster}, {ns}, description VARCHAR(400) NOT NULL, PRIMARY KEY(cluster_id,ns)");
        await Table("orbit_nodes", $"""
            {cluster}, node_id VARCHAR(100) NOT NULL, address VARCHAR(512) NOT NULL,
            version_text VARCHAR(32) NOT NULL, last_seen BIGINT NOT NULL, timeout_ms BIGINT NOT NULL,
            session_id VARCHAR(64) NOT NULL, PRIMARY KEY(cluster_id,node_id)
            """);
        await Table("orbit_hosts", $"""
            host_key CHAR(64) PRIMARY KEY, {cluster}, {ns}, grp VARCHAR(200) NOT NULL,
            service_name VARCHAR(200) NOT NULL, zone_name VARCHAR(200) NOT NULL,
            ip VARCHAR(100) NOT NULL, port INTEGER NOT NULL, weight DOUBLE PRECISION NOT NULL,
            enabled INTEGER NOT NULL, healthy INTEGER NOT NULL, ephemeral INTEGER NOT NULL,
            metadata {sql.Body} NOT NULL, last_beat BIGINT NOT NULL
            """, ("ix_hosts_lookup","cluster_id,ns,grp,service_name"), ("ix_hosts_expiry","cluster_id,ephemeral,last_beat"));
        await Table("orbit_versions", $"""
            revision {sql.Identity}, record_key CHAR(64) NOT NULL, {cluster}, {ns}, grp VARCHAR(200) NOT NULL,
            data_id VARCHAR(200) NOT NULL, kind VARCHAR(20) NOT NULL, content {sql.Body},
            modified BIGINT NOT NULL, digest VARCHAR(32) NOT NULL, live INTEGER NOT NULL
            """, ("ix_versions_key","record_key,revision"), ("ix_versions_current","cluster_id,ns,live"));
        await Table("orbit_events", $"""
            event_id {sql.Identity}, {cluster}, {ns}, event_name VARCHAR(64) NOT NULL,
            target TEXT NOT NULL, actor VARCHAR(100) NOT NULL, created_at BIGINT NOT NULL, node_id VARCHAR(100) NOT NULL
            """, ("ix_events_lookup","cluster_id,ns,event_id"));
        await db.ExecuteAsync(sql.InsertOnce("INSERT INTO orbit_schema(step_id) VALUES(2)", "step_id"), transaction: tx);
    }

    private async Task ImportV1(DbConnection db, DbTransaction tx, CancellationToken cancel)
    {
        if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM orbit_schema WHERE step_id=1", transaction:tx) > 0) return;
        var legacy = await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('instances','revisions')", transaction:tx);
        if (legacy == 1) throw new InvalidDataException("旧版数据库不完整，已停止迁移。");
        if (legacy == 2)
        {
            var session = new SqlSession(db, tx, sql, server.ClusterId, true, cancel);
            await session.Start(server);
            foreach (var json in await db.QueryAsync<string>("SELECT payload FROM instances", transaction: tx))
            {
                var host = JsonSerializer.Deserialize<Instance>(json) ?? throw new InvalidDataException("旧版实例无法解析。");
                await session.SaveInstance(host);
            }
            await session.ImportRevisions();
        }
        await db.ExecuteAsync("INSERT INTO orbit_schema(step_id) VALUES(1)", transaction:tx);
    }
}
