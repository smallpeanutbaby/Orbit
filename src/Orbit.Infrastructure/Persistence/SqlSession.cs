using System.Security.Cryptography;
using System.Text.Json;

namespace Orbit.Infrastructure.Persistence;

internal sealed partial class SqlSession(DbConnection db, DbTransaction tx, SqlDialect dialect,
    string cluster, bool write, CancellationToken cancel) : IWriteSession
{
    private string SourceNode { get; set; } = "";
    public long Now { get; private set; }
    public LeasePolicy Lease { get; private set; } = null!;

    private string RowLock => write ? dialect.ForUpdate : "";
    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, commandTimeout: 15, cancellationToken: cancel);
    private Task<int> Execute(string sql, object args) => db.ExecuteAsync(Command(sql, args));
    private async Task<List<T>> Query<T>(string sql, object? args = null) =>
        (await db.QueryAsync<T>(Command(sql, args))).AsList();
    private Task<T?> One<T>(string sql, object args) => db.QuerySingleOrDefaultAsync<T>(Command(sql, args));

    // 完整复合键以 JSON 数组编码，避免特殊字符拼接歧义和超长复合索引。
    private static string Key(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    public async Task Start(Deployment server)
    {
        SourceNode = server.NodeId;
        Now = await db.ExecuteScalarAsync<long>(Command(dialect.Clock));
        if (cluster == server.ClusterId) Lease = server.Lease;
        else
        {
            var rows = await Query<PolicyRow>(
                "SELECT unhealthy_ms AS Unhealthy,expire_ms AS Expiry FROM orbit_clusters WHERE cluster_id=@cluster",
                new { cluster });
            if (rows.Count == 0) throw Fault.Missing("服务端集群不存在。");
            Lease = new(rows[0].Unhealthy, rows[0].Expiry);
        }
    }

    private sealed class PolicyRow
    {
        public int Unhealthy { get; set; }
        public int Expiry { get; set; }
    }

    public async Task LockScope(string guard)
    {
        var p = new { cluster, guard };
        await Execute(dialect.InsertOnce(
            "INSERT INTO orbit_guards(cluster_id,scope_id) VALUES(@cluster,@guard)", "scope_id"), p);
        if (dialect.Engine != Engine.SQLite)
            await db.ExecuteScalarAsync<string>(Command(
                "SELECT scope_id FROM orbit_guards WHERE cluster_id=@cluster AND scope_id=@guard FOR UPDATE", p));
    }
}
