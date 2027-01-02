using System.Data;
using System.Data.Common;
using Dapper;
using Orbit.Infrastructure.Consensus;
using Orbit.Application.Clusters;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Recovery;

namespace Orbit.Infrastructure.Schema;

/// <summary>启动时准备数据库结构，按需导入最早开发版的 SQLite 数据，并检查节点与集群策略是否相容。</summary>
internal sealed class Migrator(SqlDialect sql, Deployment server, ConfigProtection protection)
{
    /// <summary>在首次接受请求前串行执行建表、旧库检查和集群登记。失败时让启动流程退出。</summary>
    public async Task Run(DbConnection db, CancellationToken cancel, bool standby = false, string? quorum = null)
    {
        var mysql = sql.Engine == Engine.MySQL;
        // SQLite 要在写事务开始前切换日志模式。MySQL 建表会隐式提交，用同一连接持有命名锁。
        if (sql.Engine == Engine.SQLite) await db.ExecuteAsync("PRAGMA journal_mode=WAL");
        if (mysql && await db.ExecuteScalarAsync<int>("SELECT GET_LOCK('orbit_schema_v2',30)") != 1)
            throw new TimeoutException("无法取得数据库迁移锁。");
        try
        {
            // PostgreSQL 的迁移锁随事务结束释放。SQLite 依靠写事务串行化本次升级。
            await using var owner = mysql ? null : new StoreTransaction(await db.BeginTransactionAsync(cancel));
            var tx = owner?.Current;
            if (sql.Engine == Engine.PostgreSQL)
                await db.ExecuteAsync("SELECT pg_advisory_xact_lock(70544282)", transaction: tx);
            if (sql.Engine == Engine.SqlServer)
                await db.ExecuteAsync("""
                    DECLARE @result int;
                    EXEC @result=sys.sp_getapplock @Resource=N'orbit.schema', @LockMode='Exclusive',
                        @LockOwner='Transaction', @LockTimeout=30000;
                    IF @result<0 THROW 51000, 'Orbit schema lock timeout', 1;
                    """, transaction: tx, commandTimeout: 35);
            await EnsureTables(db, tx);
            await CheckRole(db, tx, standby);
            if (!standby) await ConsensusRepository.Bind(db, tx, sql, server.ClusterId, quorum);
            else await db.ExecuteAsync(sql.InsertOnce(
                "INSERT INTO orbit_candidate(slot_id,candidate_id) VALUES(1,@candidate)", "slot_id", "orbit_candidate", "slot_id=1"),
                new { candidate = Guid.NewGuid().ToString("N") }, tx);
            if (sql.Engine == Engine.SQLite)
            {
                var context = new SqlSessionContext(db, tx!, sql, server.ClusterId, true, cancel);
                await new LegacyImporter(context).Run();
            }
            var policy = ClusterProfile.Signature(server.RequireApproval, protection);
            var settled = !standby && await ClusterProfile.CheckStartup(db, tx, server, policy, sql);
            await ReleaseSchema.Run(db, tx, sql, protection, server.ClusterId, settled, cancel);
            await SchemaCheck.Validate(db, tx, cancel);
            if (!standby)
            {
                await RegisterCluster(db, tx);
                await ClusterProfile.Record(db, tx, server.ClusterId, policy, sql);
            }
            foreach (var step in new[] { 4, 5, 6, 7 })
                await db.ExecuteAsync(sql.Step(step), transaction: tx);
            if (owner is not null) await owner.CommitAsync(cancel);
        }
        finally
        {
            // 连接可能回到池中，显式释放命名锁。释放锁不会撤销 MySQL 已完成的建表操作。
            // 连接断开时数据库已经释放锁，再执行只会用新的错误盖住中断的原因。
            if (mysql && db.State == ConnectionState.Open) await db.ExecuteAsync("SELECT RELEASE_LOCK('orbit_schema_v2')");
        }
    }

    /// <summary>首个节点写入运行模式和实例租约。后续集群节点须与已有策略相同，避免同一实例出现两种失效判定。</summary>
    private async Task RegisterCluster(DbConnection db, DbTransaction? tx)
    {
        var p = new { cluster = server.ClusterId, bad = server.Lease.UnhealthyAfterMs,
            expiry = server.Lease.ExpireAfterMs, solo = server.Standalone ? 1 : 0 };
        await db.ExecuteAsync(sql.InsertOnce("""
            INSERT INTO orbit_clusters(cluster_id,unhealthy_ms,expire_ms,standalone)
            VALUES(@cluster,@bad,@expiry,@solo)
            """, "cluster_id", "orbit_clusters", "cluster_id=@cluster"), p, tx);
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

    /// <summary>创建缺失的表和索引并记录第 2 步。已存在的表不会自动改列或校正字段类型。</summary>
    private async Task EnsureTables(DbConnection db, DbTransaction? tx)
    {
        // 表名、列和索引均由下方固定定义提供。MySQL 的索引随新表创建，其他驱动可单独补建索引。
        async Task Table(string name, string fields, params (string Name, string Columns)[] indexes)
        {
            var mysql = sql.Engine == Engine.MySQL;
            if (mysql)
                foreach (var (index, columns) in indexes) fields += $", INDEX {index}({columns})";
            await db.ExecuteAsync(sql.CreateTable(name, fields), transaction: tx);
            if (!mysql)
                foreach (var (index, columns) in indexes)
                    await sql.EnsureIndex(db, tx, name, index, columns);
        }
        const string cluster = "cluster_id VARCHAR(100) NOT NULL";
        const string ns = "ns VARCHAR(200) NOT NULL";
        await Table("orbit_schema", "step_id INTEGER PRIMARY KEY");
        if (await db.ExecuteScalarAsync<int>("SELECT COALESCE(MAX(step_id),0) FROM orbit_schema", transaction: tx) > 7)
            throw new InvalidOperationException("数据库版本高于当前服务，请使用匹配的版本。");
        await Table("orbit_replica", "slot_id INTEGER PRIMARY KEY, role_name VARCHAR(16) NOT NULL, source_id VARCHAR(100) NOT NULL, snapshot_at BIGINT NOT NULL");
        await Table("orbit_candidate", "slot_id INTEGER PRIMARY KEY, candidate_id CHAR(32) NOT NULL");
        await Table("orbit_fences", $"{cluster} PRIMARY KEY, quorum_id VARCHAR(32) NOT NULL, owner_id CHAR(32) NOT NULL, confirmed BIGINT NOT NULL");
        await Table("orbit_profiles", $"{cluster} PRIMARY KEY, release_policy VARCHAR(40) NOT NULL");
        await Table("orbit_accounts", $"{cluster}, username VARCHAR(64) NOT NULL, token_hash CHAR(64) NOT NULL, stamp CHAR(32) NOT NULL, profile {sql.Body} NOT NULL, PRIMARY KEY(cluster_id,username)", ("ix_accounts_token", "cluster_id,token_hash"));
        await Table("orbit_roles", $"{cluster}, role_name VARCHAR(64) NOT NULL, stamp CHAR(32) NOT NULL, profile {sql.Body} NOT NULL, PRIMARY KEY(cluster_id,role_name)");
        await Table("orbit_clusters", $"{cluster} PRIMARY KEY, unhealthy_ms INTEGER NOT NULL, expire_ms INTEGER NOT NULL, standalone INTEGER NOT NULL");
        // 空作用域用于节点管理，非空作用域对应单个命名空间。锁行与可删除的业务记录分开保存。
        await Table("orbit_guards", $"{cluster}, scope_id VARCHAR(200) NOT NULL, PRIMARY KEY(cluster_id,scope_id)");
        await Table("orbit_spaces", $"{cluster}, {ns}, description VARCHAR(400) NOT NULL, PRIMARY KEY(cluster_id,ns)");
        await ApplicationSchema.Ensure(db, tx, sql);
        await Table("orbit_quotas", $"""
            {cluster}, {ns}, max_keys BIGINT NOT NULL, max_bytes BIGINT NOT NULL,
            used_keys BIGINT NOT NULL, used_bytes BIGINT NOT NULL, PRIMARY KEY(cluster_id,ns)
            """);
        await Table("orbit_streams", Orbit.Infrastructure.Streaming.StreamStore.Fields,
            ("ix_stream_ns", "cluster_id,ns,kind"), ("ix_stream_seen", "last_seen"));
        await sql.AddColumn(db, tx, "orbit_streams", "revision", "BIGINT");
        await Table("orbit_nodes", $"""
            {cluster}, node_id VARCHAR(100) NOT NULL, address VARCHAR(512) NOT NULL,
            version_text VARCHAR(32) NOT NULL, last_seen BIGINT NOT NULL, timeout_ms BIGINT NOT NULL,
            session_id VARCHAR(64) NOT NULL, streams BIGINT, drain_session VARCHAR(64), move_count BIGINT,
            peer_address VARCHAR(512), settings_revision BIGINT,
            PRIMARY KEY(cluster_id,node_id)
            """);
        // 0.0.7 之前的节点不写这些列，滚动升级期间可以同时运行。
        await sql.AddColumn(db, tx, "orbit_nodes", "streams", "BIGINT");
        await sql.AddColumn(db, tx, "orbit_nodes", "drain_session", "VARCHAR(64)");
        await sql.AddColumn(db, tx, "orbit_nodes", "move_count", "BIGINT");
        await sql.AddColumn(db, tx, "orbit_nodes", "peer_address", "VARCHAR(512)");
        await sql.AddColumn(db, tx, "orbit_nodes", "settings_revision", "BIGINT");
        // 运行中修改的设置，节点标识为空串时用于整个集群。
        await Table("orbit_runtime", $"""
            {cluster}, node_id VARCHAR(100) NOT NULL, content {sql.Body} NOT NULL, revision BIGINT NOT NULL,
            updated_at BIGINT NOT NULL, actor VARCHAR(100) NOT NULL, PRIMARY KEY(cluster_id,node_id)
            """);
        await Table("orbit_hosts", $"""
            host_key CHAR(64) PRIMARY KEY, {cluster}, {ns}, grp VARCHAR(200) NOT NULL,
            service_name VARCHAR(200) NOT NULL, zone_name VARCHAR(200) NOT NULL,
            ip VARCHAR(100) NOT NULL, port INTEGER NOT NULL, weight DOUBLE PRECISION NOT NULL,
            enabled INTEGER NOT NULL, healthy INTEGER NOT NULL, ephemeral INTEGER NOT NULL,
            metadata {sql.Body} NOT NULL, last_beat BIGINT NOT NULL
            """, ("ix_hosts_lookup","cluster_id,ns,grp,service_name"), ("ix_hosts_expiry","cluster_id,ephemeral,last_beat"));
        // 实例正在使用的连接，没有保持连接时为空。
        await sql.AddColumn(db, tx, "orbit_hosts", "connection_id", "VARCHAR(32)");
        await Table("orbit_services", $"""
            record_key CHAR(64) PRIMARY KEY, {cluster}, {ns}, grp VARCHAR(200) NOT NULL, service_name VARCHAR(200) NOT NULL,
            protect_threshold DOUBLE PRECISION NOT NULL, description VARCHAR(400) NOT NULL
            """, ("ix_services_lookup","cluster_id,ns,grp,service_name"));
        // 只新增表时不提高步骤号，滚动升级期间旧版本节点可以继续运行和重启。
        // 管理员为实例地址保存的覆盖，主键与 orbit_hosts 相同。实例的记录移除后仍然保留。
        await Table("orbit_overrides", $"""
            record_key CHAR(64) PRIMARY KEY, {cluster}, {ns}, grp VARCHAR(200) NOT NULL,
            service_name VARCHAR(200) NOT NULL, zone_name VARCHAR(200) NOT NULL,
            ip VARCHAR(100) NOT NULL, port INTEGER NOT NULL, profile {sql.Body} NOT NULL,
            actor VARCHAR(100) NOT NULL, updated_at BIGINT NOT NULL
            """, ("ix_overrides_lookup","cluster_id,ns,grp,service_name"));
        // revision 是全表唯一的修订号，record_key 标识逻辑配置，live 标记当前可读取的版本。
        await Table("orbit_versions", $"""
            revision {sql.Identity}, record_key CHAR(64) NOT NULL, {cluster}, {ns}, grp VARCHAR(200) NOT NULL,
            data_id VARCHAR(200) NOT NULL, kind VARCHAR(20) NOT NULL, content {sql.Body},
            modified BIGINT NOT NULL, digest VARCHAR(32) NOT NULL, live INTEGER NOT NULL
            """, ("ix_versions_key","record_key,revision"), ("ix_versions_current","cluster_id,ns,live"));
        await Table("orbit_descriptions", $"""
            record_key CHAR(64) PRIMARY KEY, {cluster}, {ns}, grp VARCHAR(200) NOT NULL,
            data_id VARCHAR(200) NOT NULL, description VARCHAR(400) NOT NULL
            """, ("ix_descriptions_ns","cluster_id,ns"));
        await Table("orbit_events", $"""
            event_id {sql.Identity}, {cluster}, {ns}, event_name VARCHAR(64) NOT NULL,
            target TEXT NOT NULL, actor VARCHAR(100) NOT NULL, created_at BIGINT NOT NULL, node_id VARCHAR(100) NOT NULL
            """, ("ix_events_lookup","cluster_id,ns,event_id"));
        await db.ExecuteAsync(sql.Step(2), transaction: tx);
    }

    /// <summary>备库必须独占全新数据库。角色在迁移锁内固定，常规启动不能接管尚未提升的数据库。</summary>
    private async Task CheckRole(DbConnection db, DbTransaction? tx, bool standby)
    {
        var role = standby ? "standby" : "primary";
        var source = server.ClusterId;
        var existing = await db.ExecuteScalarAsync<string>(
            "SELECT role_name FROM orbit_replica WHERE slot_id=1", transaction: tx);
        if (existing is null)
        {
            if (standby && (await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM orbit_clusters", transaction: tx) != 0
                || sql.Engine == Engine.SQLite && await db.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('instances','revisions')", transaction: tx) != 0))
                throw new InvalidOperationException("请为备库使用空数据库。");
            // 避免因集群登记表损坏或被清空而把有业务记录的普通数据库误判为空备库。
            if (standby)
            {
                foreach (var table in SnapshotTable.Durable.Where(t => t.Name != "orbit_releases"))
                {
                    if (await db.ExecuteScalarAsync<int>(SqlDialect.Exists($"SELECT 1 FROM {table.Name}"), transaction: tx) == 1)
                        throw new InvalidOperationException("目标数据库已有业务记录。");
                }
            }
            await db.ExecuteAsync("INSERT INTO orbit_replica(slot_id,role_name,source_id,snapshot_at) VALUES(1,@role,@source,0)",
                new { role, source }, tx);
            return;
        }
        if (existing != role || standby && source != await db.ExecuteScalarAsync<string>(
                "SELECT source_id FROM orbit_replica WHERE slot_id=1", transaction: tx))
            throw new InvalidOperationException("数据库角色或来源不匹配。备库需显式提升后才可对外服务。");
    }
}
