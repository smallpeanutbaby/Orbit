using Dapper;
using Orbit.Application.Configuration;
using Orbit.Domain.Configuration;
using Orbit.Domain.Identity;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Persistence;

/// <summary>保存候选正文和审核状态。提案正文写入后不可更改，状态迁移只更新审批列。</summary>
internal sealed class ReleaseRepository(SqlSessionContext context) : IReleaseStore
{
    internal const string Projection = """
        SELECT release_id AS Id,ns AS NamespaceId,grp AS GroupName,data_id AS DataId,kind,
            baseline,percentage,state,author,reviewer,created_at AS CreatedAt,updated_at AS UpdatedAt,targets,priority
        """;

    /// <inheritdoc />
    public async Task<ConfigRelease> Add(ConfigRelease proposal)
    {
        var change = proposal.Change;
        var key = change.Key;
        var record = RecordKey.Config(context.Cluster, key);
        var binding = ConfigProtection.Binding(record, change.Format, proposal.CreatedAt,
            change.ExpectedRevision, proposal.Percentage, proposal.Author, proposal.Targets?.ToString(), proposal.Priority);
        var args = new
        {
            record, cluster = context.Cluster, ns = key.NamespaceId, grp = key.Group, key.Name, change.Format,
            body = context.Protection.Protect(change.Content, binding), digest = context.Protection.Marker,
            change.ExpectedRevision, proposal.Percentage, proposal.Status, proposal.Author, proposal.CreatedAt,
            targets = proposal.Targets?.ToString(), proposal.Priority
        };
        const string insert = """
            INSERT INTO orbit_releases(record_key,cluster_id,ns,grp,data_id,kind,content,digest,
                baseline,percentage,state,author,created_at,updated_at,targets,priority)
            VALUES(@record,@cluster,@ns,@grp,@Name,@Format,@body,@digest,
                @ExpectedRevision,@Percentage,@Status,@Author,@CreatedAt,@CreatedAt,@targets,@Priority)
            """;
        long id;
        if (context.Dialect.Engine == Engine.MySQL)
        {
            await context.Execute(insert, args);
            id = await context.Scalar<long>("SELECT LAST_INSERT_ID()");
        }
        else if (context.Dialect.Engine == Engine.SqlServer)
            id = await context.Scalar<long>(insert + "; SELECT CAST(SCOPE_IDENTITY() AS bigint)", args);
        else id = await context.Scalar<long>(insert + " RETURNING release_id", args);
        return proposal with { Id = id };
    }

    /// <inheritdoc />
    public Task Update(ConfigRelease release) =>
        context.Execute("""
            UPDATE orbit_releases SET state=@Status,reviewer=@Reviewer,updated_at=@UpdatedAt
            WHERE cluster_id=@cluster AND ns=@ns AND release_id=@Id
            """, new { release.Status, release.Reviewer, release.UpdatedAt, cluster = context.Cluster,
                ns = release.Change.Key.NamespaceId, release.Id });

    /// <inheritdoc />
    public async Task<ConfigRelease?> Find(string ns, long id) =>
        (await context.One<ReleaseRow>(Projection + """
            ,content,digest FROM orbit_releases WHERE cluster_id=@cluster AND ns=@ns AND release_id=@id
            """ + context.RowLock, new { cluster = context.Cluster, ns, id }))?.Map(context);

    /// <inheritdoc />
    public async Task<List<ReleaseSummary>> List(string ns, long? before, Permissions permissions)
    {
        var args = new DynamicParameters(new { cluster = context.Cluster, ns, before });
        var visible = ConfigVisibility.Filter(permissions, ns, args, includeMetadata: false);
        var predicate = before is null ? "" : " AND release_id<@before";
        var rows = await context.Query<ReleaseRow>(Projection + """
            ,CASE WHEN content IS NULL THEN 1 ELSE 0 END AS Deleted
            FROM orbit_releases WHERE cluster_id=@cluster AND ns=@ns
            """ + predicate + visible + " ORDER BY release_id DESC" + context.Dialect.Page("50"), args);
        return rows.Select(r => r.Summary()).ToList();
    }

    /// <inheritdoc />
    public async Task<List<ConfigRelease>> Active(string ns) =>
        (await context.Query<ReleaseRow>(Projection + """
            ,content,digest FROM orbit_releases WHERE cluster_id=@cluster AND ns=@ns AND state='canary'
            """, new { cluster = context.Cluster, ns })).Select(row => row.Map(context)).ToList();

    /// <inheritdoc />
    public async Task<List<Canary>> Canaries(ConfigKey[] keys)
    {
        var ids = keys.Select(key => RecordKey.Config(context.Cluster, key)).ToArray();
        var rows = await context.Query<ReleaseRow>(CanariesByKey(context.Dialect), new { cluster = context.Cluster, ids });
        return rows.ConvertAll(Canary);
    }

    /// <summary>按记录键查询灰度，参数为 cluster 和 ids。</summary>
    internal static string CanariesByKey(SqlDialect dialect) =>
        CanarySql + " AND record_key" + dialect.AnyKey("@ids") + dialect.SeekRecord("orbit_releases", "ix_releases_active");

    /// <inheritdoc />
    public async Task<List<Canary>> Canaries(string ns) =>
        (await context.Query<ReleaseRow>(CanarySql + " AND ns=@ns", new { cluster = context.Cluster, ns })).ConvertAll(Canary);

    private const string CanarySql = """
        SELECT release_id AS Id,ns AS NamespaceId,grp AS GroupName,data_id AS DataId,baseline,percentage,targets,priority
        FROM orbit_releases WHERE cluster_id=@cluster AND state='canary'
        """;

    private static Canary Canary(ReleaseRow r) =>
        new(r.Identity(), r.Id, r.Percentage, r.Baseline, CanaryTargets.Parse(r.Targets), r.Order);
}
