using System.Data;
using System.Data.Common;
using Dapper;
using Microsoft.Data.Sqlite;
using Orbit.Application.Streaming;
using Orbit.Infrastructure.Database;

namespace Orbit.Infrastructure.Streaming;

/// <summary>跨节点的在线订阅目录。储存的是临时连接，不参与业务快照、审批或持久实例恢复。</summary>
public sealed class StreamStore(DatabaseOptions options) : IStreamStore
{
    internal const string Columns = """
        lease_id,item_id,cluster_id,ns,grp,kind,resource_name,app_id,client_id,actor,node_id,connected_at,last_seen,protocol
        """;
    internal const string Fields = """
        lease_id CHAR(32) NOT NULL, item_id CHAR(32) NOT NULL, cluster_id VARCHAR(100) NOT NULL,
        ns VARCHAR(200) NOT NULL, grp VARCHAR(200) NOT NULL, kind VARCHAR(16) NOT NULL,
        resource_name VARCHAR(200) NOT NULL, app_id VARCHAR(64), client_id VARCHAR(200),
        actor VARCHAR(100) NOT NULL, node_id VARCHAR(100) NOT NULL, connected_at BIGINT NOT NULL,
        last_seen BIGINT NOT NULL, protocol VARCHAR(16) NOT NULL, PRIMARY KEY(lease_id,item_id)
        """;

    // 最长批量监听为 30 秒。崩溃后记录最多可见 45 秒，再过一个有效期后由其他接入或续约触发物理删除。
    private const int LifetimeMs = 45_000;
    private readonly SqlDialect _dialect = new(options.Engine);
    private long _nextSweep;

    /// <inheritdoc />
    public async Task Register(StreamLease lease, CancellationToken ct)
    {
        using var turn = await options.EnterWriteAsync(ct);
        await using var db = options.Create();
        await db.OpenAsync(ct);
        var now = await Clock(db, ct);
        await Sweep(db, now, ct);
        var rows = lease.Targets.Select(target => new
        {
            lease.Id, item = Guid.NewGuid().ToString("N"), lease.Scope.ClusterId, target.NamespaceId, target.Group,
            target.Kind, target.Name, lease.Client.AppId, lease.Client.ClientId, lease.Scope.Actor, lease.NodeId,
            now, lease.Protocol
        }).ToArray();
        await Write(db, $"""
            INSERT INTO orbit_streams({Columns}) VALUES (@Id,@item,@ClusterId,@NamespaceId,@Group,@Kind,
                @Name,@AppId,@ClientId,@Actor,@NodeId,@now,@now,@Protocol)
            """, rows, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> Renew(IReadOnlyCollection<string> leases, CancellationToken ct)
    {
        using var turn = await options.EnterWriteAsync(ct);
        await using var db = options.Create();
        await db.OpenAsync(ct);
        var now = await Clock(db, ct);
        await Sweep(db, now, ct);
        var alive = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ids in leases.Chunk(500))
        {
            // 更新行数在各驱动中含义不同，先查出仍然有效的租约。有效租约不会被清理，更新时只需按主键定位。
            var valid = (await db.QueryAsync<string>(new CommandDefinition(
                "SELECT DISTINCT lease_id FROM orbit_streams WHERE lease_id" + _dialect.AnyKey("@ids", 32) + " AND last_seen>@cutoff",
                new { ids, cutoff = now - LifetimeMs }, cancellationToken: ct))).ToArray();
            if (valid.Length == 0) continue;
            await Write(db, "UPDATE orbit_streams SET last_seen=@now WHERE lease_id" + _dialect.AnyKey("@valid", 32),
                new { valid, now }, ct);
            alive.UnionWith(valid);
        }
        return alive;
    }

    /// <inheritdoc />
    public async Task Remove(StreamLease lease, CancellationToken ct)
    {
        using var turn = await options.EnterWriteAsync(ct);
        await using var db = options.Create();
        await db.OpenAsync(ct);
        await Write(db, $"DELETE FROM orbit_streams WHERE cluster_id=@ClusterId AND lease_id={_dialect.Key("@Id", 32)}",
            new { lease.Scope.ClusterId, lease.Id }, ct);
    }

    /// <inheritdoc />
    public async Task<SubscriptionPage> List(string cluster, SubscriptionFilter filter, CancellationToken ct)
    {
        await using var db = options.Create();
        await db.OpenAsync(ct);
        var cutoff = await Clock(db, ct) - LifetimeMs;
        await using var tx = db is SqliteConnection sqlite
            ? sqlite.BeginTransaction(deferred: true)
            : await db.BeginTransactionAsync(_dialect.Engine == Engine.SqlServer
                ? IsolationLevel.Serializable : IsolationLevel.RepeatableRead, ct);
        var where = " FROM orbit_streams WHERE cluster_id=@cluster AND ns=@NamespaceId AND last_seen>@cutoff";
        if (filter.Kind is not null) where += " AND kind=@Kind";
        if (filter.Group is not null) where += " AND grp=@Group";
        if (filter.Name is not null) where += " AND resource_name=@Name";
        if (filter.AppId is not null) where += " AND app_id=@AppId";
        var args = new { cluster, filter.NamespaceId, cutoff, filter.Kind, filter.Group, filter.Name, filter.AppId,
            filter.PageSize, skip = (filter.Page - 1L) * filter.PageSize };
        var total = await db.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COUNT(*)" + where, args, tx,
            cancellationToken: ct));
        var rows = await db.QueryAsync<Row>(new CommandDefinition("""
            SELECT item_id AS Id, ns AS NamespaceId, kind, grp AS GroupName, resource_name AS Name,
                app_id AS AppId, client_id AS ClientId, actor, node_id AS NodeId, connected_at AS ConnectedAt,
                last_seen AS LastSeen, protocol
            """ + where + " ORDER BY connected_at DESC,item_id" +
            _dialect.Page("@PageSize", "@skip"), args, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return new(total, filter.Page, filter.PageSize, rows.Select(row => new Subscription(row.Id, row.NamespaceId,
            row.Kind, row.GroupName, row.Name, row.AppId, row.ClientId, row.Actor, row.NodeId,
            row.ConnectedAt, row.LastSeen, row.Protocol)).ToArray());
    }

    // Group 是 SQL 保留字，在存储映射中使用 GroupName。
    private sealed record Row(string Id, string NamespaceId, string Kind, string GroupName, string Name,
        string? AppId, string? ClientId, string Actor, string NodeId, long ConnectedAt, long LastSeen, string Protocol);

    private Task<long> Clock(DbConnection db, CancellationToken ct) =>
        db.ExecuteScalarAsync<long>(new CommandDefinition(_dialect.Clock, cancellationToken: ct));

    // 每个进程最多每半分钟请求一次清理，在线列表查询本身始终只读。
    private async Task Sweep(DbConnection db, long now, CancellationToken ct)
    {
        var next = Volatile.Read(ref _nextSweep);
        if (next > now || Interlocked.CompareExchange(ref _nextSweep, now + 30_000, next) != next) return;
        // 直接按时间删除会先锁索引再锁数据行，还会锁住相邻的有效租约，与续约形成死锁。
        // 超过两个有效期的租约不可能再续约，可以不加锁查出，再按主键删除。
        var stale = await db.QueryAsync<string>(new CommandDefinition(
            "SELECT DISTINCT lease_id FROM orbit_streams WHERE last_seen<=@cutoff", new { cutoff = now - 2 * LifetimeMs },
            cancellationToken: ct));
        foreach (var ids in stale.Chunk(500))
            await Write(db, "DELETE FROM orbit_streams WHERE lease_id" + _dialect.AnyKey("@ids", 32), new { ids }, ct);
    }

    // MySQL 默认的可重复读会锁住记录之间的间隙，使登记与续约互相等待，因此与其他业务写入一样使用读已提交。
    // 每批单独提交，事务内始终按主键顺序加锁。
    private static async Task Write(DbConnection db, string sql, object args, CancellationToken ct)
    {
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }
}
