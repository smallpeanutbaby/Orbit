using Orbit.Domain.Configuration;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Persistence;

/// <summary>
/// 配置的说明单独保存，修改时不产生新版本。删除配置后仍保留，从回收站找回时说明不会丢失，删除命名空间时一并清除。
/// </summary>
internal sealed class DescriptionRepository(SqlSessionContext context)
{
    private const string Select = "SELECT ns AS NamespaceId,grp AS GroupName,data_id AS DataId,description FROM orbit_descriptions WHERE ";

    public async Task<string> Find(ConfigKey key) => await context.Scalar<string>(
        $"SELECT description FROM orbit_descriptions WHERE record_key={context.Dialect.Key("@id")}",
        new { id = RecordKey.Config(context.Cluster, key) }) ?? "";

    /// <summary>读取整个命名空间的说明。</summary>
    public async Task<Dictionary<ConfigKey, string>> List(string ns) => Index(
        await context.Query<DescriptionRow>(Select + "cluster_id=@cluster AND ns=@ns", new { cluster = context.Cluster, ns }));

    /// <summary>读取一页配置的说明。</summary>
    public async Task<Dictionary<ConfigKey, string>> List(IReadOnlyCollection<VersionRow> rows)
    {
        if (rows.Count == 0) return [];
        var ids = rows.Select(row => RecordKey.Config(context.Cluster, row.Identity())).Distinct().ToArray();
        return Index(await context.Query<DescriptionRow>(Select + "record_key" + context.Dialect.AnyKey("@ids"), new { ids }));
    }

    public Task Save(ConfigKey key, string description)
    {
        var id = RecordKey.Config(context.Cluster, key);
        if (description.Length == 0)
            return context.Execute($"DELETE FROM orbit_descriptions WHERE record_key={context.Dialect.Key("@id")}", new { id });
        return context.Execute(context.Dialect.Upsert("""
            INSERT INTO orbit_descriptions(record_key,cluster_id,ns,grp,data_id,description)
            VALUES(@id,@cluster,@ns,@grp,@name,@description)
            """, "orbit_descriptions", "record_key", "record_key=@id", "description=@description"),
            new { id, cluster = context.Cluster, ns = key.NamespaceId, grp = key.Group, name = key.Name, description });
    }

    private static Dictionary<ConfigKey, string> Index(List<DescriptionRow> rows) =>
        rows.ToDictionary(row => new ConfigKey(row.NamespaceId, row.GroupName, row.DataId), row => row.Description);
}
