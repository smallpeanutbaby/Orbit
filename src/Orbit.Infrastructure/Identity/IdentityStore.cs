using System.Text.Json;
using Dapper;
using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Infrastructure.Consensus;
using Orbit.Application.Identity;
using Orbit.Domain.Common;
using Orbit.Domain.Identity;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Identity;

/// <summary>
/// 按服务端集群隔离的身份仓储。单条查询不持有跨请求事务，变更与审计同事务提交。
/// profile 仅存账号资料，凭据摘要单独索引，查询账号列表时不读取摘要列。
/// </summary>
public sealed class IdentityStore(DatabaseOptions database, Deployment server, IWriteConsensus consensus) : IIdentityStore
{
    private readonly SqlDialect _sql = new(database.Engine);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Account>> List(string cluster, CancellationToken ct)
    {
        await using var db = database.Create();
        await db.OpenAsync(ct);
        var rows = await db.QueryAsync<string>(new CommandDefinition(
            "SELECT profile FROM orbit_accounts WHERE cluster_id=@cluster ORDER BY username",
            new { cluster }, commandTimeout: 15, cancellationToken: ct));
        return rows.Select(Read).ToArray();
    }

    /// <inheritdoc />
    public async Task<Account?> Find(string cluster, string username, CancellationToken ct)
    {
        await using var db = database.Create();
        await db.OpenAsync(ct);
        var row = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT profile FROM orbit_accounts WHERE cluster_id=@cluster AND username=@username",
            new { cluster, username }, commandTimeout: 15, cancellationToken: ct));
        return row is null ? null : Read(row);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, Account>> Resolve(string cluster, IReadOnlyCollection<string> digests,
        CancellationToken ct)
    {
        await using var db = database.Create();
        await db.OpenAsync(ct);
        var rows = await db.QueryAsync<(string Digest, string Profile)>(new CommandDefinition(
            "SELECT token_hash,profile FROM orbit_accounts WHERE cluster_id=@cluster AND token_hash" + _sql.AnyKey("@digests"),
            new { cluster, digests = digests.ToArray() }, commandTimeout: 15, cancellationToken: ct));
        return rows.ToDictionary(row => row.Digest, row => Read(row.Profile), StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, Account>> Credentials(string cluster, CancellationToken ct)
    {
        await using var db = database.Create();
        await db.OpenAsync(ct);
        var rows = await db.QueryAsync<(string Digest, string Profile)>(new CommandDefinition(
            "SELECT token_hash,profile FROM orbit_accounts WHERE cluster_id=@cluster",
            new { cluster }, commandTimeout: 15, cancellationToken: ct));
        // 已撤销凭据的账号保存的是占位符，长度不足的一律跳过。
        return rows.Where(row => row.Digest.Trim().Length == 64).ToDictionary(row => row.Digest, row => Read(row.Profile));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> Versions(string cluster, IReadOnlyCollection<string> usernames,
        CancellationToken ct)
    {
        await using var db = database.Create();
        await db.OpenAsync(ct);
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var names in usernames.Chunk(500))
        {
            var filter = _sql.Engine == Engine.PostgreSQL ? "=ANY(@names)" : " IN @names";
            foreach (var (name, stamp) in await db.QueryAsync<(string, string)>(new CommandDefinition(
                         "SELECT username,stamp FROM orbit_accounts WHERE cluster_id=@cluster AND username" + filter,
                         new { cluster, names }, commandTimeout: 15, cancellationToken: ct)))
                versions[name] = stamp;
        }
        return versions;
    }

    private static Account Read(string profile) => JsonSerializer.Deserialize<Account>(profile)
        ?? throw new InvalidOperationException("无法读取账号资料。");

    /// <inheritdoc />
    public Task<Account> Save(UserScope scope, Account account, string? expectedVersion, string? digest,
        string action, CancellationToken ct) => Write(scope, action, account.Username, async context =>
    {
        // 取得锁之后再读取角色，保存的规则不会早于同时提交的角色修改。
        var saved = account.Resolve(account.Roles.Count == 0 ? new Dictionary<string, Role>() : await RolesByName(context));
        var args = new
        {
            cluster = scope.ClusterId, saved.Username, stamp = saved.Version,
            profile = JsonSerializer.Serialize(saved), expectedVersion,
            // 撤销时物理清除旧摘要。占位符不可能匹配令牌的十六进制摘要。
            digest = saved.HasCredential ? digest : "-"
        };
        if (expectedVersion is null)
        {
            if (await context.Scalar<int>(
                    "SELECT COUNT(*) FROM orbit_accounts WHERE cluster_id=@cluster AND username=@Username", args) > 0)
                throw new Fault(ErrorCode.AccountExists, "该账号已存在。");
            await context.Execute("""
                INSERT INTO orbit_accounts(cluster_id,username,token_hash,stamp,profile)
                VALUES(@cluster,@Username,@digest,@stamp,@profile)
                """, args);
        }
        else
        {
            var changed = await context.Execute("""
                UPDATE orbit_accounts SET profile=@profile, stamp=@stamp, token_hash=COALESCE(@digest,token_hash)
                WHERE cluster_id=@cluster AND username=@Username AND stamp=@expectedVersion
                """, args);
            if (changed != 1) throw new Fault(ErrorCode.AccountChanged, "账号已更新，请刷新后再操作。");
        }
        return saved;
    }, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Role>> Roles(string cluster, CancellationToken ct)
    {
        await using var db = database.Create();
        await db.OpenAsync(ct);
        var rows = await db.QueryAsync<string>(new CommandDefinition(
            "SELECT profile FROM orbit_roles WHERE cluster_id=@cluster ORDER BY role_name",
            new { cluster }, commandTimeout: 15, cancellationToken: ct));
        return rows.Select(ReadRole).ToArray();
    }

    /// <inheritdoc />
    public Task SaveRole(UserScope scope, Role role, string? expectedVersion, CancellationToken ct) =>
        Write(scope, expectedVersion is null ? "role.create" : "role.update", role.Name, async context =>
    {
        var args = new { cluster = scope.ClusterId, role.Name, stamp = role.Version, profile = JsonSerializer.Serialize(role), expectedVersion };
        if (expectedVersion is null)
        {
            if (await context.Scalar<int>("SELECT COUNT(*) FROM orbit_roles WHERE cluster_id=@cluster AND role_name=@Name", args) > 0)
                throw new Fault(ErrorCode.RoleExists, "该角色已存在。");
            return await context.Execute(
                "INSERT INTO orbit_roles(cluster_id,role_name,stamp,profile) VALUES(@cluster,@Name,@stamp,@profile)", args);
        }
        if (await context.Execute("""
            UPDATE orbit_roles SET profile=@profile, stamp=@stamp
            WHERE cluster_id=@cluster AND role_name=@Name AND stamp=@expectedVersion
            """, args) != 1) throw new Fault(ErrorCode.RoleChanged, "角色已更新，请刷新后再操作。");
        // 账号中保存了角色规则的副本，与角色一起提交，任何节点都不会读到新旧混合的权限。
        var roles = await RolesByName(context);
        foreach (var member in await Members(context, role.Name))
        {
            var updated = member.Refresh(roles);
            await context.Execute("UPDATE orbit_accounts SET profile=@profile, stamp=@stamp WHERE cluster_id=@cluster AND username=@Username",
                new { cluster = scope.ClusterId, updated.Username, stamp = updated.Version, profile = JsonSerializer.Serialize(updated) });
        }
        return 1;
    }, ct);

    /// <inheritdoc />
    public Task DropRole(UserScope scope, string name, string expectedVersion, CancellationToken ct) =>
        Write(scope, "role.delete", name, async context =>
    {
        var args = new { cluster = scope.ClusterId, name, expectedVersion };
        if (await context.Scalar<string>("SELECT stamp FROM orbit_roles WHERE cluster_id=@cluster AND role_name=@name", args) is not { } stamp)
            throw new Fault(ErrorCode.RoleNotFound, "角色不存在。");
        if (stamp != expectedVersion) throw new Fault(ErrorCode.RoleChanged, "角色已更新，请刷新后再操作。");
        if (await Members(context, name) is { Count: > 0 } members)
            throw new Fault(ErrorCode.RoleInUse, $"还有 {members.Count} 个账号使用此角色，请先解除，例如 {members[0].Username}。");
        return await context.Execute("DELETE FROM orbit_roles WHERE cluster_id=@cluster AND role_name=@name", args);
    }, ct);

    private static async Task<Dictionary<string, Role>> RolesByName(SqlSessionContext context) =>
        (await context.Query<string>("SELECT profile FROM orbit_roles WHERE cluster_id=@cluster", new { cluster = context.Cluster }))
        .Select(ReadRole).ToDictionary(role => role.Name);

    // 修改角色很少发生，账号数量有限，直接筛选资料，不另外维护绑定关系表。
    private static async Task<List<Account>> Members(SqlSessionContext context, string role) =>
        [.. (await context.Query<string>("SELECT profile FROM orbit_accounts WHERE cluster_id=@cluster ORDER BY username",
            new { cluster = context.Cluster })).Select(Read).Where(account => account.Roles.Contains(role))];

    private static Role ReadRole(string profile) => JsonSerializer.Deserialize<Role>(profile)
        ?? throw new InvalidOperationException("无法读取角色资料。");

    // 账号和角色共用一把锁，变更与审计在同一事务内提交。
    private async Task<T> Write<T>(UserScope scope, string action, string target, Func<SqlSessionContext, Task<T>> change, CancellationToken ct)
    {
        var ready = await consensus.Ready(scope.ClusterId, ct);
        using var turn = await database.EnterWrite(ct);
        await using var db = database.Create();
        await db.OpenAsync(ct);
        await using var tx = new StoreTransaction(await db.BeginTransactionAsync(ct));
        var context = new SqlSessionContext(db, tx.Current, _sql, scope.ClusterId, true, ct);
        // 新建时目标行尚不存在，先取得与集群管理相同的锁，确保并发创建只有一个成功。
        await context.LockScope("");
        if (scope.ClusterId != server.ClusterId) await new NodeRepository(context).ReadLease();
        var result = await change(context);
        // 账号和角色属于集群，管理事件统一落在 public。审计只记录名称，不记录凭据。
        var now = await context.Scalar<long>(_sql.Clock);
        await new AuditRepository(context, server.NodeId).Append("public", action, target, scope.Actor, now);
        await ConsensusRepository.Confirm(context, consensus, ct, ready: ready);
        await context.Flush();
        await tx.CommitAsync(ct);
        return result;
    }
}
