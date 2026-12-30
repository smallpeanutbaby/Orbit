using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Recovery;

/// <summary>在一致的只读快照下导出单一集群。新文件完整落盘前保留上次的可恢复版本。</summary>
public sealed class SnapshotWriter(DatabaseOptions database, string cluster)
{
    /// <summary>调用者应为该路径安排唯一写入者，并使用支持同目录原子重命名的文件系统。</summary>
    public async Task<long> Export(string path, byte[] key, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var stamp = await Copy(temporary, key, ct);
            File.Move(temporary, path, overwrite: true);
            return stamp;
        }
        finally { File.Delete(temporary); }
    }

    private async Task<long> Copy(string path, byte[] key, CancellationToken ct)
    {
        await using var db = database.Create();
        await db.OpenAsync(ct);
        await using var tx = db is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true)
            : await db.BeginTransactionAsync(database.Engine == Engine.SqlServer
                ? IsolationLevel.Serializable : IsolationLevel.RepeatableRead, ct);
        var clock = new SqlDialect(database.Engine).Clock;
        var args = new { cluster };
        var stamp = await db.ExecuteScalarAsync<long>(clock, transaction: tx);
        var policy = await db.QuerySingleAsync<PolicyRow>("""
            SELECT unhealthy_ms AS Unhealthy,expire_ms AS Expiry FROM orbit_clusters
            WHERE cluster_id=@cluster AND EXISTS (SELECT 1 FROM orbit_replica WHERE slot_id=1 AND role_name='primary')
            """, args, tx);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var output = new SnapshotStream(file, key, true);
        output.Write(new SnapshotHeader(SnapshotTable.CurrentFormat, cluster, stamp, policy.Unhealthy, policy.Expiry));
        foreach (var table in SnapshotTable.Durable)
        {
            output.Write(table.Name);
            var sql = $"SELECT {table.Fields} FROM {table.Name} WHERE cluster_id=@cluster";
            if (table.Name == "orbit_hosts") sql += " AND ephemeral=0";
            await using var rows = await db.ExecuteReaderAsync(new CommandDefinition(sql, args, tx,
                commandTimeout: 300, cancellationToken: ct));
            var values = new object[rows.FieldCount];
            while (await rows.ReadAsync(ct))
            {
                rows.GetValues(values);
                for (var j = 0; j < values.Length; j++)
                    if (values[j] is DBNull) values[j] = null!;
                output.Write(values);
            }
            output.Write(Array.Empty<object>());
        }
        output.Write("complete");
        await tx.CommitAsync(ct);
        file.Flush(flushToDisk: true);
        return stamp;
    }
}
