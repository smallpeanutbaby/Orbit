using System.Text.Json;
using Dapper;
using Orbit.Application.Applications;
using Orbit.Domain.Applications;
using Orbit.Domain.Configuration;
using Orbit.Domain.Identity;
using Orbit.Domain.Naming;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Applications;

/// <summary>
/// 每个应用保存一份有界资料，服务、配置和审批数据始终查询原表。各类关联分别批量查询，
/// 不按实例或配置数量执行逐行请求。所在事务与审计和空间锁共享。
/// </summary>
internal sealed class ApplicationRepository(SqlSessionContext context) : IApplicationStore
{
    private string MatchNames => context.Dialect.Engine == Engine.PostgreSQL ? "= ANY(@ids)" : "IN @ids";

    /// <inheritdoc />
    public async Task<List<ManagedApplication>> List(string ns)
    {
        var rows = await context.Query<string>("""
            SELECT profile FROM orbit_applications WHERE cluster_id=@cluster AND ns=@ns ORDER BY app_code
            """, new { cluster = context.Cluster, ns });
        return rows.Select(row => JsonSerializer.Deserialize<ManagedApplication>(row)
            ?? throw new InvalidDataException("无法读取应用资料。")).ToList();
    }

    /// <inheritdoc />
    public async Task<List<AccountLink>> Accounts(IReadOnlyList<string> usernames)
    {
        if (usernames.Count == 0) return [];
        var rows = await context.Query<string>(
            "SELECT profile FROM orbit_accounts WHERE cluster_id=@cluster AND username " + MatchNames + " ORDER BY username",
            new { cluster = context.Cluster, ids = usernames.ToArray() });
        return rows.Select(row => JsonSerializer.Deserialize<Account>(row)
                ?? throw new InvalidDataException("无法读取账号资料。"))
            .Where(account => account.Kind == "service")
            .Select(account => new AccountLink(account.Username, account.Enabled, account.HasCredential)).ToList();
    }

    /// <inheritdoc />
    public async Task<List<Instance>> Instances(string ns, IReadOnlyList<ServiceLink> services)
    {
        if (services.Count == 0) return [];
        var args = new DynamicParameters(new { cluster = context.Cluster, ns });
        // 只按服务名查询会混入未授权分组的同名服务。仅参数序号参与拼接。
        var clauses = new List<string>();
        for (var i = 0; i < services.Count; i++)
        {
            args.Add($"g{i}", services[i].Group);
            args.Add($"s{i}", services[i].Service);
            clauses.Add($"(grp=@g{i} AND service_name=@s{i})");
        }
        var rows = await context.Query<HostRow>(InstanceRepository.HostSql +
            " WHERE cluster_id=@cluster AND ns=@ns AND (" + string.Join(" OR ", clauses) + ")", args);
        return rows.Select(row => row.Map()).ToList();
    }

    /// <inheritdoc />
    public async Task<List<ConfigMetadata>> Configs(string ns, IReadOnlyList<ConfigLink> configs)
    {
        if (configs.Count == 0) return [];
        var rows = await context.Query<VersionRow>(ConfigRepository.Headers +
            " AND live=1 AND record_key" + context.Dialect.AnyKey("@ids") + " ORDER BY revision DESC",
            ConfigFilter(ns, configs));
        var descriptions = await new DescriptionRepository(context).List(rows);
        return rows.ConvertAll(row => ConfigRepository.Header(row, descriptions));
    }

    /// <inheritdoc />
    public async Task<List<ReleaseSummary>> Releases(string ns, IReadOnlyList<ConfigLink> configs)
    {
        if (configs.Count == 0) return [];
        var rows = await context.Query<ReleaseRow>(ReleaseRepository.Projection + """
            ,CASE WHEN content IS NULL THEN 1 ELSE 0 END AS Deleted
            FROM orbit_releases WHERE cluster_id=@cluster AND ns=@ns AND record_key
            """ + context.Dialect.AnyKey("@ids") + " ORDER BY release_id DESC" + context.Dialect.Page("50"),
            ConfigFilter(ns, configs));
        return rows.Select(row => row.Summary()).ToList();
    }

    private object ConfigFilter(string ns, IReadOnlyList<ConfigLink> configs) => new
    {
        cluster = context.Cluster, ns,
        ids = configs.Select(item => RecordKey.Config(context.Cluster, item.Address(ns))).ToArray()
    };

    /// <inheritdoc />
    public Task Save(ManagedApplication app)
    {
        const string insert = """
            INSERT INTO orbit_applications(cluster_id,ns,app_code,profile)
            VALUES(@cluster,@NamespaceId,@Code,@profile)
            """;
        var sql = context.Dialect.Upsert(insert, "orbit_applications", "cluster_id,ns,app_code",
            "cluster_id=@cluster AND ns=@NamespaceId AND app_code=@Code", "profile=@profile");
        return context.Execute(sql,
            new { cluster = context.Cluster, app.NamespaceId, app.Code, profile = JsonSerializer.Serialize(app) });
    }

    /// <inheritdoc />
    public Task Delete(string ns, string code) => context.Execute(
        "DELETE FROM orbit_applications WHERE cluster_id=@cluster AND ns=@ns AND app_code=@code",
        new { cluster = context.Cluster, ns, code });
}
