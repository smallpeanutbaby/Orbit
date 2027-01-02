using System.Data;
using System.Data.Common;
using Dapper;
using Microsoft.Data.Sqlite;
using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Infrastructure.Database;

namespace Orbit.Infrastructure.Streaming;

/// <summary>跨节点的在线订阅目录。储存的是临时连接，不参与业务快照、审批或持久实例恢复。</summary>
public sealed class StreamStore(DatabaseOptions options) : IStreamStore
{
    internal const string Columns = """
        lease_id,item_id,cluster_id,ns,grp,kind,resource_name,app_id,client_id,actor,node_id,connected_at,last_seen,protocol,revision
        """;
    internal const string Fields = """
        lease_id CHAR(32) NOT NULL, item_id CHAR(32) NOT NULL, cluster_id VARCHAR(100) NOT NULL,
        ns VARCHAR(200) NOT NULL, grp VARCHAR(200) NOT NULL, kind VARCHAR(16) NOT NULL,
        resource_name VARCHAR(200) NOT NULL, app_id VARCHAR(64), client_id VARCHAR(200),
        actor VARCHAR(100) NOT NULL, node_id VARCHAR(100) NOT NULL, connected_at BIGINT NOT NULL,
        last_seen BIGINT NOT NULL, protocol VARCHAR(16) NOT NULL, revision BIGINT, PRIMARY KEY(lease_id,item_id)
        """;

    // 最长批量监听为 30 秒。崩溃后记录最多可见 45 秒，再过一个有效期后由其他接入或续约触发物理删除。
    private const int LifetimeMs = 45_000;
    // SQL Server 一条语句最多 2100 个参数，每行使用 13 个。
    private const int RowsPerInsert = 100;
    private const int RowsPerUpdate = 200;
    // 按模式订阅在类型后附加此后缀，避免与名称本身含有星号的订阅混淆。
    private const string Suffix = "-pattern";
    // 同时符合一个名称的不同模式通常只有几个，限制数量以免参数过多。
    private const int MaxPatterns = 500;
    private readonly SqlDialect _dialect = new(options.Engine);
    private long _nextSweep;

    /// <inheritdoc />
    public async Task Register(IReadOnlyCollection<StreamLease> leases, CancellationToken ct)
    {
        using var turn = await options.EnterWrite(ct);
        await using var db = options.Create();
        await db.OpenAsync(ct);
        var now = await Clock(db, ct);
        await Sweep(db, now, ct);
        var rows = leases.OrderBy(lease => lease.Id, StringComparer.Ordinal)
            .SelectMany(lease => lease.Targets, (lease, target) => (lease, target));
        await using var tx = new StoreTransaction(await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct));
        foreach (var chunk in rows.Chunk(RowsPerInsert))
        {
            var values = new DynamicParameters(new { now });
            var lines = chunk.Select((row, i) =>
            {
                var (lease, target) = row;
                object?[] fields = [lease.Id, Guid.NewGuid().ToString("N"), lease.Scope.ClusterId, target.NamespaceId, target.Group,
                    target.IsPattern ? target.Kind + Suffix : target.Kind, target.Name, lease.Client.AppId, lease.Client.ClientId, lease.Scope.Actor, lease.NodeId, lease.Protocol];
                for (var n = 0; n < fields.Length; n++) values.Add($"p{i}_{n}", fields[n], DbType.String);
                values.Add($"p{i}_r", lease.RevisionOf(target), DbType.Int64);
                string Name(int n) => $"@p{i}_{n}";
                return $"({string.Join(',', Enumerable.Range(0, 11).Select(Name))},@now,@now,{Name(11)},@p{i}_r)";
            });
            await db.ExecuteAsync(new CommandDefinition($"INSERT INTO orbit_streams({Columns}) VALUES {string.Join(',', lines)}",
                values, tx.Current, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> Renew(IReadOnlyCollection<string> leases, IReadOnlyDictionary<string, long> revisions,
        CancellationToken ct)
    {
        using var turn = await options.EnterWrite(ct);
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
        foreach (var chunk in revisions.Where(item => alive.Contains(item.Key)).Chunk(RowsPerUpdate)) await SaveRevisions(db, chunk, ct);
        return alive;
    }

    // 发布一个配置时，全部监听者收到同一个修订号。许多客户端刚连接时各不相同，用一条语句分别写入。
    private Task SaveRevisions(DbConnection db, KeyValuePair<string, long>[] items, CancellationToken ct)
    {
        var values = new DynamicParameters(new { ids = items.Select(item => item.Key).ToArray(), revision = items[0].Value });
        var value = "@revision";
        if (items.Any(item => item.Value != items[0].Value))
        {
            value = "CASE lease_id " + string.Join(' ', items.Select((_, i) => $"WHEN @k{i} THEN @r{i}")) + " ELSE revision END";
            for (var i = 0; i < items.Length; i++)
            {
                values.Add("k" + i, items[i].Key, DbType.String);
                values.Add("r" + i, items[i].Value, DbType.Int64);
            }
        }
        return Write(db, $"UPDATE orbit_streams SET revision={value} WHERE lease_id" + _dialect.AnyKey("@ids", 32), values, ct);
    }

    /// <inheritdoc />
    public async Task Remove(IReadOnlyCollection<StreamLease> leases, CancellationToken ct)
    {
        using var turn = await options.EnterWrite(ct);
        await using var db = options.Create();
        await db.OpenAsync(ct);
        foreach (var ids in leases.Select(lease => lease.Id).Order(StringComparer.Ordinal).Chunk(500))
            await Write(db, "DELETE FROM orbit_streams WHERE lease_id" + _dialect.AnyKey("@ids", 32), new { ids }, ct);
    }

    /// <inheritdoc />
    public async Task<SubscriptionPage> List(string cluster, SubscriptionFilter filter, CancellationToken ct)
    {
        await using var db = options.Create();
        await db.OpenAsync(ct);
        var cutoff = await Clock(db, ct) - LifetimeMs;
        await using var tx = new StoreTransaction(db is SqliteConnection sqlite
            ? sqlite.BeginTransaction(deferred: true)
            : await db.BeginTransactionAsync(options.ReadIsolation, ct));
        var where = " FROM orbit_streams WHERE cluster_id=@cluster AND ns=@NamespaceId AND last_seen>@cutoff";
        if (filter.Kind is not null) where += " AND kind IN (@Kind,@patternKind)";
        if (filter.Group is not null) where += " AND grp=@Group";
        if (filter.AppId is not null) where += " AND app_id=@AppId";
        var args = new DynamicParameters(new { cluster, filter.NamespaceId, cutoff, filter.Kind, patternKind = filter.Kind + Suffix,
            filter.Group, filter.Name, filter.AppId, filter.PageSize, skip = (filter.Page - 1L) * filter.PageSize });
        if (filter.Name is not null)
        {
            // 变更一个配置或服务也会通知按模式订阅它的客户端，查找订阅者时要一起列出。
            const string pattern = "kind IN ('service-pattern','config-pattern')";
            var patterns = await db.QueryAsync<string>(new CommandDefinition($"SELECT DISTINCT resource_name{where} AND {pattern}", args,
                tx.Current, cancellationToken: ct));
            args.Add("patterns", patterns.Where(text => text == filter.Name || NamePattern.Parse(text).Matches(filter.Name))
                .Take(MaxPatterns).DefaultIfEmpty("").ToArray());
            where += $" AND ((resource_name=@Name AND NOT {pattern}) OR (resource_name{_dialect.AnyText("@patterns")} AND {pattern}))";
        }
        var total = await db.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COUNT(*)" + where, args, tx.Current,
            cancellationToken: ct));
        var rows = await db.QueryAsync<Row>(new CommandDefinition("""
            SELECT item_id AS Id, ns AS NamespaceId, kind, grp AS GroupName, resource_name AS Name,
                app_id AS AppId, client_id AS ClientId, actor, node_id AS NodeId, connected_at AS ConnectedAt,
                last_seen AS LastSeen, protocol, revision
            """ + where + " ORDER BY connected_at DESC,item_id" +
            _dialect.Page("@PageSize", "@skip"), args, tx.Current, cancellationToken: ct));
        var versions = filter.Single is null ? null : await db.QueryAsync<CountRow>(new CommandDefinition(
            "SELECT revision, COUNT(*) AS Clients" + where + " GROUP BY revision ORDER BY revision DESC", args,
            tx.Current, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return new(total, filter.Page, filter.PageSize, rows.Select(row =>
        {
            var pattern = row.Kind.EndsWith(Suffix, StringComparison.Ordinal);
            return new Subscription(row.Id, row.NamespaceId, pattern ? row.Kind[..^Suffix.Length] : row.Kind, row.GroupName, row.Name,
                row.AppId, row.ClientId, row.Actor, row.NodeId, row.ConnectedAt, row.LastSeen, row.Protocol, pattern, row.Revision);
        }).ToArray(), versions?.Select(row => new RevisionCount(row.Revision, row.Clients)).ToArray());
    }

    // Group 是 SQL 保留字，在存储映射中使用 GroupName。
    private sealed record Row(string Id, string NamespaceId, string Kind, string GroupName, string Name,
        string? AppId, string? ClientId, string Actor, string NodeId, long ConnectedAt, long LastSeen, string Protocol, long? Revision);

    // 计数在各数据库中的类型不同，按属性赋值时才会转换。
    private sealed class CountRow
    {
        public long? Revision { get; init; }
        public long Clients { get; init; }
    }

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
        await using var tx = new StoreTransaction(await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct));
        await db.ExecuteAsync(new CommandDefinition(sql, args, tx.Current, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }
}
