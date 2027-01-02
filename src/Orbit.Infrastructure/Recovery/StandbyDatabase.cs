using System.Data.Common;
using System.Text.Json;
using Dapper;
using Orbit.Infrastructure.Consensus;
using Orbit.Application.Clusters;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Schema;

namespace Orbit.Infrastructure.Recovery;

/// <summary>把已签封的单集群快照应用到独立备库。写入、校验与更新水位都在一个事务中完成。</summary>
public sealed class StandbyDatabase(DatabaseOptions database, Deployment server, ConfigProtection protection, IWriteConsensus consensus)
{
    // 正文较大时提前写入，不超过 MySQL 默认的单包上限。
    private const int BatchCharacters = 1 << 20;
    // 一条语句写入多行，减少与数据库的往返。SQL Server 的参数超过几百个后反而变慢。
    private readonly int _batchRows = database.Engine == Engine.SqlServer ? 25 : 50;
    private readonly SqlDialect _sql = new(database.Engine);
    // 备库独占数据库，可以整表清空。逐行删除几十万行要几分钟，还会在 PostgreSQL 中留下同样多的死行。
    // MySQL 的 TRUNCATE 会立即提交事务，SQLite 没有这条语句，它对不带条件的 DELETE 已有同样的优化。
    private readonly string _clear = database.Engine is Engine.PostgreSQL or Engine.SqlServer ? "TRUNCATE TABLE " : "DELETE FROM ";

    /// <summary>初始化备库并拒绝已有主库。备库不加入节点列表，也不接受业务写入。</summary>
    public async Task Prepare(CancellationToken ct)
    {
        if (database.Engine == Engine.SQLite) Directory.CreateDirectory(database.DirectoryPath);
        await using var db = database.Create();
        await db.OpenAsync(ct);
        await new Migrator(_sql, server, protection).Run(db, ct, standby: true);
    }

    /// <summary>跳过重复快照并拒绝回退。加载时允许发布者原子替换目录项，已打开的旧文件仍可读完。</summary>
    public async Task<long> Apply(string path, byte[] key, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var input = new SnapshotStream(file, key, false);
        var header = input.Read<SnapshotHeader>();
        if (header.Format is < 1 or > SnapshotTable.CurrentFormat || header.Cluster != server.ClusterId || header.Unhealthy != server.Lease.UnhealthyAfterMs
            || header.Expire != server.Lease.ExpireAfterMs || header.Timestamp <= 0)
            throw new InvalidDataException("快照版本、来源集群或租约参数不符。");

        await using var db = database.Create();
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var previous = await Watermark(db, tx);
        if (previous > header.Timestamp) throw new InvalidOperationException("不能回退备库水位。");
        if (previous == header.Timestamp) return previous;
        foreach (var table in SnapshotTable.Durable)
        {
            // 旧格式不含后来增加的表。导入旧快照时不能遗留上一份快照的数据。
            if (header.Format < table.Since)
            {
                await db.ExecuteAsync(_clear + table.Name, transaction: tx,
                    commandTimeout: SqlSessionContext.MaintenanceSeconds);
                continue;
            }
            var preserveIds = _sql.Engine == Engine.SqlServer && table.Identity is not null;
            if (preserveIds) await db.ExecuteAsync($"SET IDENTITY_INSERT {table.Name} ON", transaction: tx);
            try { await Replace(table, table.FieldsIn(header.Format), db, tx, input, ct); }
            finally
            {
                if (preserveIds) await db.ExecuteAsync($"SET IDENTITY_INSERT {table.Name} OFF", transaction: tx);
            }
        }
        if (input.Read<string>() != "complete" || file.Position != file.Length)
            throw new InvalidDataException("快照未正确结束。");
        // 恢复前先用目标密钥验证或轮换正文。不能把缺失旧密钥的问题留到切流以后才暴露。
        var context = new SqlSessionContext(db, tx, _sql, server.ClusterId, true, ct, protection,
            SqlSessionContext.MaintenanceSeconds);
        await ReleaseSchema.VerifyAndRotate(context);
        await context.Execute("DELETE FROM orbit_clusters WHERE cluster_id=@Cluster", new { header.Cluster });
        await context.Execute("""
            INSERT INTO orbit_clusters(cluster_id,unhealthy_ms,expire_ms,standalone)
            VALUES(@Cluster,@Unhealthy,@Expire,@solo)
            """, new { header.Cluster, header.Unhealthy, header.Expire, solo = server.Standalone ? 1 : 0 });
        await db.ExecuteAsync("UPDATE orbit_replica SET snapshot_at=@Timestamp WHERE slot_id=1", new { header.Timestamp }, tx);
        await tx.CommitAsync(ct);
        return header.Timestamp;
    }

    // 备库独占数据库，单表替换不会保留来源已删除的数据。
    private async Task Replace(SnapshotTable table, string columns, DbConnection db, DbTransaction tx, SnapshotStream input, CancellationToken ct)
    {
        if (input.Read<string>() != table.Name) throw new InvalidDataException("快照表顺序错误。");
        var fields = columns.Split(',');
        var index = Array.IndexOf(fields, "cluster_id");
        await db.ExecuteAsync(new CommandDefinition(_clear + table.Name, transaction: tx,
            commandTimeout: SqlSessionContext.MaintenanceSeconds, cancellationToken: ct));
        // 直接添加参数。Dapper 每加一个参数都会查找重名，SQL Server 的驱动要逐个比较，处理器用时多出一倍以上。
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandTimeout = SqlSessionContext.MaintenanceSeconds;
        var (rows, characters) = (0, 0);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var row = input.Read<JsonElement[]>();
            if (rows > 0 && (row.Length == 0 || rows == _batchRows || characters >= BatchCharacters))
            {
                var values = Enumerable.Range(0, rows).Select(line =>
                    $"({string.Join(',', fields.Select((_, i) => $"@v{line * fields.Length + i}"))})");
                command.CommandText = $"INSERT INTO {table.Name}({columns}) VALUES{string.Join(',', values)}";
                await command.ExecuteNonQueryAsync(ct);
                command.Parameters.Clear();
                (rows, characters) = (0, 0);
            }
            if (row.Length == 0) break;
            if (row.Length != fields.Length || row[index].GetString() != server.ClusterId)
                throw new InvalidDataException("快照记录范围不匹配。");
            for (var i = 0; i < row.Length; i++)
            {
                object? value = row[i].ValueKind switch
                {
                    JsonValueKind.String => row[i].GetString(),
                    JsonValueKind.Number when SnapshotTable.IsDecimal(fields[i]) => row[i].GetDouble(),
                    JsonValueKind.Number => row[i].GetInt64(),
                    JsonValueKind.Null => null,
                    _ => throw new InvalidDataException("快照列类型异常。")
                };
                var parameter = command.CreateParameter();
                parameter.ParameterName = "v" + (rows * fields.Length + i);
                parameter.Value = value ?? DBNull.Value;
                if (value is string text)
                {
                    // 固定长度档位，SQL Server 才能为同一条语句复用执行计划。
                    parameter.Size = text.Length <= 4000 ? 4000 : -1;
                    characters += text.Length;
                }
                command.Parameters.Add(parameter);
            }
            rows++;
        }
    }

    private async Task<long> Watermark(DbConnection db, DbTransaction tx) =>
        await db.QuerySingleOrDefaultAsync<long?>($"""
            SELECT snapshot_at FROM orbit_replica{_sql.UpdateHint} WHERE slot_id=1 AND role_name='standby' AND source_id=@cluster
            """ + _sql.ForUpdate, new { cluster = server.ClusterId }, tx)
            ?? throw new InvalidOperationException("仅匹配的备库能接收快照或执行提升。");

    /// <summary>必须先隔离旧主库。与应用快照互斥，提升后即使旧同步进程重启也不能继续覆盖。</summary>
    public async Task<long> Promote(int maxAgeSeconds, CancellationToken ct)
    {
        await using var db = database.Create();
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var stamp = await Watermark(db, tx);
        var now = await db.ExecuteScalarAsync<long>(_sql.Clock, transaction: tx);
        if (stamp == 0 || stamp > now || now - stamp > maxAgeSeconds * 1000L)
            throw new InvalidOperationException("没有可提升的快照，或快照超过允许的时间差。");
        var context = new SqlSessionContext(db, tx, _sql, server.ClusterId, true, ct, protection,
            SqlSessionContext.MaintenanceSeconds);
        if (await new NodeRepository(context).ReadLease() != server.Lease ||
            await context.Scalar<int>("SELECT standalone FROM orbit_clusters WHERE cluster_id=@cluster",
                new { cluster = server.ClusterId }) != (server.Standalone ? 1 : 0))
            throw new InvalidOperationException("提升参数与备库运行模式或租约不符。");
        await ReleaseSchema.VerifyAndRotate(context);
        // PostgreSQL 的序列与事务回滚独立。只在完整校验之后、提升前按当前数据校准。
        if (database.Engine == Engine.PostgreSQL)
        {
            foreach (var table in SnapshotTable.Durable)
            {
                if (table.Identity is not { } id) continue;
                await db.ExecuteAsync($"SELECT setval(pg_get_serial_sequence('{table.Name}','{id}'), COALESCE(MAX({id}),0)+1,false) FROM {table.Name}",
                    transaction: tx);
            }
        }
        await ClusterProfile.Record(db, tx, server.ClusterId, ClusterProfile.Signature(server.RequireApproval, protection), _sql);
        await db.ExecuteAsync("UPDATE orbit_replica SET role_name='primary' WHERE slot_id=1", transaction: tx);
        await new AuditRepository(context, server.NodeId).Append("public", "replica.promote", stamp.ToString(), "system:operator", now);
        // 候选身份由目标库本地生成且不随快照复制。确认后旧持有者的下一次写入会被拒绝。
        var candidate = await context.Scalar<string>("SELECT candidate_id FROM orbit_candidate WHERE slot_id=1")
            ?? throw new InvalidDataException("缺少目标备库身份。");
        await ConsensusRepository.Confirm(context, consensus, ct, candidate);
        await context.Flush();
        await tx.CommitAsync(ct);
        return stamp;
    }
}
