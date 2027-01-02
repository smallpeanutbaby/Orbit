using Dapper;
using Orbit.Application.Configuration;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.Infrastructure.Database;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Persistence;

/// <summary>维护当前配置、含正文的历史和长轮询所需的修订号，所有操作按服务端集群隔离。</summary>
internal sealed class ConfigRepository(SqlSessionContext context)
{
    // 后续查询追加当前版本或历史内容条件。别名与 VersionRow 属性对应。
    internal const string Versions = """
        SELECT ns AS NamespaceId, grp AS GroupName, data_id AS DataId, kind, content, digest,
            revision, modified FROM orbit_versions WHERE cluster_id=@cluster
        """;

    internal const string Headers = """
        SELECT ns AS NamespaceId,grp AS GroupName,data_id AS DataId,kind,revision,modified FROM orbit_versions v
        WHERE cluster_id=@cluster AND ns=@ns
        """;

    private const string Count = "SELECT COUNT(*) FROM orbit_versions v WHERE cluster_id=@cluster AND ns=@ns";

    // 加密正文逐条解密，限制一次查找的数量，避免一个请求长时间占用数据库连接。
    private const int MaxScan = 5000;

    private readonly DescriptionRepository _descriptions = new(context);

    // 按记录键查询和修改都使用这个索引。
    private const string KeyIndex = "ix_versions_key";
    private readonly string _seek = Seek(context);

    private static string Seek(SqlSessionContext context) => context.Dialect.SeekRecord("orbit_versions", KeyIndex);

    // 身份键与格式从数据库行重建，确保密文与配置对象匹配。
    internal ConfigVersion Read(VersionRow row)
    {
        var version = row.Map();
        var key = new ConfigKey(version.NamespaceId, version.Group, version.Key);
        var binding = ConfigProtection.Binding(RecordKey.Config(context.Cluster, key), version.Format, version.ModifiedAt);
        return version with { Content = context.Protection.Reveal(version.Content, row.Digest, binding) };
    }

    internal static ConfigMetadata Header(VersionRow row, Dictionary<ConfigKey, string> descriptions, ConfigMatch? match = null) =>
        new(row.NamespaceId, row.GroupName, row.DataId, row.Kind, row.Revision, row.Modified,
            descriptions.GetValueOrDefault(row.Identity(), ""), match);

    /// <summary>只选择概览所需标识、类型、修订和说明，无须访问正文。</summary>
    public async Task<List<ConfigMetadata>> Metadata(string ns)
    {
        var descriptions = await _descriptions.List(ns);
        return (await context.Query<VersionRow>(Headers + " AND live=1 ORDER BY revision DESC",
            new { cluster = context.Cluster, ns })).ConvertAll(row => Header(row, descriptions));
    }

    /// <summary>先按当前集群、空间、授权和筛选条件限定行，再计数和翻页。已恢复键不再出现在删除列表。</summary>
    public async Task<ConfigPage> Search(ConfigFilter filter)
    {
        if (filter.Content is not { } text)
        {
            var (count, headers) = await Page(filter, metadataOnly: true);
            var notes = await _descriptions.List(headers);
            return new(count, headers.ConvertAll(row => Header(row, notes)));
        }
        // 匹配结果会显示正文片段，因此只在有读取权限的配置中查找。
        var (total, rows) = context.Protection.Marker.Length == 0
            ? await Page(filter, metadataOnly: false) : await Scan(filter, text);
        var descriptions = await _descriptions.List(rows);
        return new(total, rows.ConvertAll(row => Header(row, descriptions, ConfigMatch.Find(row.Content ?? "", text))));
    }

    /// <summary>一次查询取得整页已授权的稳定版正文，避免每个键单独查询。</summary>
    public async Task<ExportPage> Export(ConfigFilter filter)
    {
        var (total, rows) = await Page(filter with { Deleted = false }, metadataOnly: false);
        return new(total, rows.ConvertAll(Read), await _descriptions.List(rows));
    }

    // 加密的正文不能由数据库查找，须逐条解密后比较。每批 32 条，只保留当前页，内存占用与配置总数无关。
    private async Task<(long Total, List<VersionRow> Rows)> Scan(ConfigFilter filter, string text)
    {
        var (args, where) = Criteria(filter with { Content = null }, metadataOnly: false);
        var candidates = await context.Scalar<long>(Count + where, args);
        if (candidates > MaxScan)
            throw Fault.Invalid($"正文已加密，一次最多查找 {MaxScan} 条配置，请先指定分组或配置键缩小范围。");
        var skip = ((long)filter.Page - 1) * filter.PageSize;
        var (total, page, before) = (0L, new List<VersionRow>(), long.MaxValue);
        while (true)
        {
            args.Add("before", before);
            var rows = await context.Query<VersionRow>(Versions + " AND ns=@ns" + where +
                " AND revision<@before ORDER BY revision DESC" + context.Dialect.Page("32"), args);
            foreach (var row in rows)
            {
                before = row.Revision;
                row.Content = Read(row).Content;
                if (!row.Content.Contains(text, StringComparison.Ordinal)) continue;
                if (total++ >= skip && page.Count < filter.PageSize) page.Add(row);
            }
            if (rows.Count < 32) return (total, page);
        }
    }

    // 两种投影共用筛选、授权与计数。仅导出和正文搜索读取正文和密钥指纹。
    private async Task<(long Total, List<VersionRow> Rows)> Page(ConfigFilter filter, bool metadataOnly)
    {
        var (args, where) = Criteria(filter, metadataOnly);
        args.Add("size", filter.PageSize);
        args.Add("skip", ((long)filter.Page - 1) * filter.PageSize);
        var total = await context.Scalar<long>(Count + where, args);
        var projection = metadataOnly ? Headers : Versions + " AND ns=@ns";
        var rows = await context.Query<VersionRow>(projection + where + " ORDER BY revision DESC" +
            context.Dialect.Page("@size", "@skip"), args);
        return (total, rows);
    }

    private (DynamicParameters Args, string Where) Criteria(ConfigFilter filter, bool metadataOnly)
    {
        var ns = filter.NamespaceId;
        var args = new DynamicParameters(new
        {
            cluster = context.Cluster, ns, grp = filter.Group, term = filter.Key, text = filter.Content
        });
        var where = ConfigVisibility.Filter(filter.Permissions, ns, args, metadataOnly);
        where += filter.Deleted ? """
             AND content IS NULL AND NOT EXISTS (
                 SELECT 1 FROM orbit_versions newer WHERE newer.record_key=v.record_key AND newer.revision>v.revision)
            """ : " AND live=1";
        if (filter.Group is not null) where += " AND grp=@grp";
        if (filter.Key is not null) where += Contains("data_id", "@term");
        if (filter.Content is not null) where += Contains("content", "@text");
        return (args, where);
    }

    // 四种数据库的结果一致，都区分大小写。
    private string Contains(string column, string parameter) => context.Dialect.Engine switch
    {
        Engine.PostgreSQL => $" AND strpos({column},{parameter})>0",
        Engine.SqlServer => $" AND CHARINDEX({parameter},{column})>0",
        _ => $" AND instr({column},{parameter})>0"
    };

    /// <summary>读取唯一生效的版本。删除后没有生效行，写入时读取此行并加锁以核对期望修订号。</summary>
    public async Task<ConfigVersion?> Current(ConfigKey key) =>
        (await context.One<VersionRow>(Versions + $" AND record_key={context.Dialect.Key("@id")} AND live=1" + context.RowLock + _seek,
            new { cluster = context.Cluster, id = RecordKey.Config(context.Cluster, key) })) is { } row ? Read(row) : null;

    /// <summary>批量读取生效的版本，不加行锁。写事务已经持有命名空间的写锁，其他事务不会修改这些行。</summary>
    public async Task<List<ConfigVersion>> Current(ConfigKey[] keys) =>
        (await context.Query<VersionRow>(CurrentSql(context), new { cluster = context.Cluster, ids = Ids(context, keys) })).ConvertAll(Read);

    private static string CurrentSql(SqlSessionContext context) => context.Dialect.Engine == Engine.PostgreSQL
        ? Versions.Replace("FROM orbit_versions", "FROM " + Newest) + " AND live=1"
        : Versions + " AND live=1 AND record_key" + context.Dialect.AnyKey("@ids") + Seek(context);

    // 生效的版本一定是修订号最大的一条。反复发布后，已经失效、尚未清理的旧行远多于有效的行，
    // PostgreSQL 按键扫描时要逐一跳过。逐个键从索引末端读取一行，耗时与旧行的数量无关。
    private const string Newest = """
        unnest(CAST(@ids AS CHAR(64)[])) AS wanted(id)
            CROSS JOIN LATERAL (SELECT * FROM orbit_versions WHERE record_key=wanted.id ORDER BY revision DESC LIMIT 1) newest
        """;

    private static string[] Ids(SqlSessionContext context, ConfigKey[] keys) => [.. keys.Distinct().Select(key => RecordKey.Config(context.Cluster, key))];

    /// <summary>用一次往返取得写入之前需要核对的生效版本、灰度和配额。</summary>
    public async Task<ConfigState> State(string ns, ConfigKey[] keys)
    {
        var rows = context.Take<StateRows>(keys);
        if (rows is null)
        {
            await using var results = await context.QueryMany(StateSql(context), new { cluster = context.Cluster, ids = Ids(context, keys), ns });
            rows = await StateRows.Read(results);
        }
        return new(rows.Versions.ConvertAll(Read), rows.Canaries.Select(row => row.Identity()).ToHashSet(), rows.Quota);
    }

    /// <summary>与写事务的开头一起读取需要核对的内容，由 <see cref="State"/> 取得结果。</summary>
    internal static EarlyQuery Early(SqlSessionContext context, string ns, ConfigKey[] keys) =>
        new(keys, StateSql(context), new { ids = Ids(context, keys), ns }, async results => await StateRows.Read(results));

    private static string StateSql(SqlSessionContext context) =>
        $"{CurrentSql(context)}; {ReleaseRepository.CanariesByKey(context.Dialect)}; {QuotaRepository.Select}";

    private sealed record StateRows(List<VersionRow> Versions, List<ReleaseRow> Canaries, ConfigQuota? Quota)
    {
        internal static async Task<StateRows> Read(SqlMapper.GridReader results) => new((await results.ReadAsync<VersionRow>()).AsList(),
            (await results.ReadAsync<ReleaseRow>()).AsList(), await results.ReadSingleOrDefaultAsync<ConfigQuota>());
    }

    /// <summary>列出仍有生效版本的命名空间。</summary>
    public Task<List<string>> Namespaces() =>
        context.Query<string>("SELECT DISTINCT ns FROM orbit_versions WHERE cluster_id=@cluster AND live=1",
            new { cluster = context.Cluster });

    /// <summary>返回保留下来的正文版本，包括当前版本和删除前的内容，跳过删除标记。</summary>
    public async Task<List<ConfigVersion>> History(ConfigKey key) =>
        (await context.Query<VersionRow>(Versions +
            $" AND record_key={context.Dialect.Key("@id")} AND content IS NOT NULL ORDER BY revision DESC" + _seek,
            new { cluster = context.Cluster, id = RecordKey.Config(context.Cluster, key) })).Select(Read).ToList();

    /// <summary>批量获取生效版本的修订号，长轮询无需传输正文。不存在或已删除的键不会出现在结果中。</summary>
    public async Task<Dictionary<ConfigKey, long>> Revisions(ConfigKey[] keys)
    {
        const string columns = "SELECT ns AS NamespaceId, grp AS GroupName, data_id AS DataId, revision FROM ";
        const string live = " WHERE cluster_id=@cluster AND live=1";
        var sql = context.Dialect.Engine == Engine.PostgreSQL ? columns + Newest + live
            : columns + "orbit_versions" + live + " AND record_key" + context.Dialect.AnyKey("@ids") + _seek;
        var rows = await context.Query<VersionRow>(sql, new { cluster = context.Cluster, ids = Ids(context, keys) });
        return rows.ToDictionary(r => new ConfigKey(r.NamespaceId, r.GroupName, r.DataId), r => r.Revision);
    }

    /// <summary>取同一分组内以指定内容开头的全部生效版本的修订号，不读取正文。</summary>
    public async Task<Dictionary<ConfigKey, long>> RevisionsByPrefix(string ns, string group, string prefix)
    {
        var filter = prefix.Length == 0 ? "" : " AND " + SqlDialect.StartsWith("data_id", "@prefix");
        var rows = await context.Query<(string Name, long Revision)>(
            "SELECT data_id,revision FROM orbit_versions WHERE cluster_id=@cluster AND ns=@ns AND grp=@group AND live=1" + filter,
            new { cluster = context.Cluster, ns, group, prefix = SqlDialect.Prefix(prefix) });
        return rows.ToDictionary(row => new ConfigKey(ns, group, row.Name), row => row.Revision);
    }

    /// <summary>在同一写事务内撤销旧版本的生效状态、追加新修订并裁剪超出条数限制的历史，数据库往返次数不随数量增长。</summary>
    public async Task<List<ConfigVersion>> Append(IReadOnlyCollection<Change> changes, long now, int historyLimit)
    {
        var items = changes.ToDictionary(change => RecordKey.Config(context.Cluster, change.Key));
        var ids = items.Keys.ToArray();
        var postgres = context.Dialect.Engine == Engine.PostgreSQL;
        await context.Post(postgres
            ? $"UPDATE orbit_versions v SET live=0 FROM {Newest} WHERE v.revision=newest.revision AND v.live=1"
            : context.Dialect.Update("orbit_versions", "live=0", KeyIndex) + " WHERE record_key" + context.Dialect.AnyKey("@ids") + " AND live=1",
            ("ids", ids));
        // 删除也占一个修订号，但正文为 NULL 且 live 为 0。空字符串仍是有效正文。
        await context.Insert("orbit_versions(record_key,cluster_id,ns,grp,data_id,kind,content,modified,digest,live)",
            items.Select(item =>
            {
                var (id, (key, format, content, _, _)) = item;
                var body = context.Protection.Protect(content, ConfigProtection.Binding(id, format, now));
                return new object?[] { id, context.Cluster, key.NamespaceId, key.Group, key.Name, format, body, now,
                    context.Protection.Marker, content is null ? 0 : 1 };
            }));

        // 修订号在全表分配，同一键的编号可能不连续，所以按行数定位应删除的版本，删除标记也计入上限。
        // 记录键已经包含集群，只用索引即可得到结果。
        var ranked = postgres
            ? """
              SELECT wanted.id AS record_key,revision,position FROM unnest(CAST(@ids AS CHAR(64)[])) AS wanted(id)
              CROSS JOIN LATERAL (SELECT revision,ROW_NUMBER() OVER (ORDER BY revision DESC) AS position
                  FROM orbit_versions WHERE record_key=wanted.id) versions
              """
            : $"""
              SELECT record_key,revision,ROW_NUMBER() OVER (PARTITION BY record_key ORDER BY revision DESC) AS position
              FROM orbit_versions{context.Dialect.WithIndex(KeyIndex)} WHERE record_key{context.Dialect.AnyKey("@ids")}
              """;
        // 估计的行数变化后，PostgreSQL 可能改用位图扫描，它不会跳过已经确认失效的旧行，耗时增加数倍。
        var found = await context.Query<PositionRow>((postgres ? "SET LOCAL enable_bitmapscan=off; " : "") +
            $"SELECT record_key AS Id,revision,position FROM ({ranked}) ranked WHERE position=1 OR position>@historyLimit",
            new { ids, historyLimit });
        foreach (var obsolete in found.Where(row => row.Position > historyLimit).Select(row => row.Revision).Chunk(500))
            await context.Post(context.Dialect.Delete("orbit_versions") + " WHERE revision" + context.Dialect.AnyText("@obsolete"),
                ("obsolete", obsolete));
        return [.. from row in found where row.Position == 1
            let change = items[row.Id] let key = change.Key where change.Content is not null
            select new ConfigVersion(key.NamespaceId, key.Group, key.Name, change.Format, change.Content!, row.Revision, now)];
    }
}
