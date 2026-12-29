namespace Orbit.Infrastructure.Persistence;

internal sealed partial class SqlSession
{
    private string ConfigId(ConfigKey key) => Key(cluster, key.NamespaceId, key.Group, key.DataId);
    private const string Versions = """
        SELECT ns AS NamespaceId, grp AS GroupName, data_id AS DataId, kind, content,
            revision, modified, digest FROM orbit_versions WHERE cluster_id=@cluster
        """;

    public async Task<ConfigVersion?> Config(ConfigKey key) =>
        (await One<VersionRow>(Versions + " AND record_key=@id AND live=1" + RowLock,
            new { cluster, id = ConfigId(key) }))?.Map();

    public async Task<List<ConfigVersion>> Configs(string ns) =>
        (await Query<VersionRow>(Versions + " AND ns=@ns AND live=1 ORDER BY revision DESC",
            new { cluster, ns })).Select(r => r.Map()).ToList();

    public async Task<List<ConfigVersion>> History(ConfigKey key) =>
        (await Query<VersionRow>(Versions + " AND record_key=@id AND content IS NOT NULL ORDER BY revision DESC",
            new { cluster, id = ConfigId(key) })).Select(r => r.Map()).ToList();

    public async Task<Dictionary<ConfigKey, string>> Digests(ConfigKey[] keys)
    {
        var ids = keys.Select(ConfigId).ToArray();
        var filter = dialect.Engine == Engine.PostgreSQL ? "= ANY(@ids)" : "IN @ids";
        var rows = await Query<VersionRow>("""
            SELECT ns AS NamespaceId, grp AS GroupName, data_id AS DataId, digest FROM orbit_versions
            WHERE cluster_id=@cluster AND live=1 AND record_key
            """ + " " + filter, new { cluster, ids });
        return rows.ToDictionary(r => new ConfigKey(r.NamespaceId, r.GroupName, r.DataId), r => r.Digest);
    }

    public async Task Append(Change change, int historyLimit)
    {
        var key = change.Key;
        var id = ConfigId(key);
        await Execute("UPDATE orbit_versions SET live=0 WHERE cluster_id=@cluster AND record_key=@id AND live=1",
            new { cluster, id });
        await Execute("""
            INSERT INTO orbit_versions(record_key,cluster_id,ns,grp,data_id,kind,content,modified,digest,live)
            VALUES(@id,@cluster,@ns,@grp,@DataId,@Type,@Content,@now,@digest,@live)
            """, new { id, cluster, ns = key.NamespaceId, grp = key.Group, key.DataId,
                change.Type, change.Content, now = Now, digest = change.Digest(), live = change.Content is null ? 0 : 1 });

        var obsolete = await db.ExecuteScalarAsync<long?>(Command("""
            SELECT revision FROM orbit_versions WHERE record_key=@id AND cluster_id=@cluster
            ORDER BY revision DESC LIMIT 1 OFFSET @historyLimit
            """, new { id, cluster, historyLimit }));
        if (obsolete.HasValue)
            await Execute("DELETE FROM orbit_versions WHERE record_key=@id AND cluster_id=@cluster AND revision<=@obsolete",
                new { id, cluster, obsolete });
    }

    // 仅由旧版 SQLite 升级流程调用。保留原始修订号及删除标记。
    public async Task ImportRevisions()
    {
        var rows = await Query<VersionRow>("""
            SELECT ns AS NamespaceId,grp AS GroupName,data_id AS DataId,kind,content,revision,modified,md5 AS Digest
            FROM revisions ORDER BY revision DESC
            """);
        var seen = new HashSet<string>();
        foreach (var r in rows)
        {
            var id = ConfigId(new(r.NamespaceId, r.GroupName, r.DataId));
            var live = seen.Add(id) && r.Content is not null ? 1 : 0;
            await Execute("""
                INSERT INTO orbit_versions(revision,record_key,cluster_id,ns,grp,data_id,kind,content,modified,digest,live)
                VALUES(@Revision,@id,@cluster,@NamespaceId,@GroupName,@DataId,@Kind,@Content,@Modified,@Digest,@live)
                """, new { r.Revision, id, cluster, r.NamespaceId, r.GroupName, r.DataId, r.Kind, r.Content,
                    r.Modified, r.Digest, live });
        }
    }

    private sealed class VersionRow
    {
        public string NamespaceId { get; set; } = "";
        public string GroupName { get; set; } = "";
        public string DataId { get; set; } = "";
        public string Kind { get; set; } = "";
        public string? Content { get; set; }
        public long Revision { get; set; }
        public long Modified { get; set; }
        public string Digest { get; set; } = "";
        public ConfigVersion Map() => new(NamespaceId, GroupName, DataId, Kind,
            Content ?? throw new InvalidDataException("配置记录异常。"), Revision, Modified, Digest);
    }
}
