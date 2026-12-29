using System.Text.Json;
using Orbit.Domain.Naming;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Persistence.Rows;

namespace Orbit.Infrastructure.Schema;

/// <summary>在 SQLite 升级事务中检查旧表，将其导入本次启动指定的集群，原表保留供核对。</summary>
internal sealed class LegacyImporter(SqlSessionContext context)
{
    /// <summary>导入标记属于整个 SQLite 文件。切换集群 ID 或再次启动都不会重复导入。</summary>
    public async Task Run()
    {
        if (await context.Scalar<int>("SELECT COUNT(*) FROM orbit_schema WHERE step_id=1") > 0) return;
        var legacy = await context.Scalar<int>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('instances','revisions')");
        if (legacy == 1) throw new InvalidDataException("旧版数据库不完整，已停止迁移。");
        if (legacy == 2)
        {
            await ImportInstances();
            await ImportRevisions();
        }

        // 全新数据库也记录检查完成。任一步失败都会随事务回滚，避免留下不完整的导入标记。
        await context.Execute("INSERT INTO orbit_schema(step_id) VALUES(1)");
    }

    /// <summary>旧实例以 JSON 保存且不含服务端集群，复用实例仓储重建当前集群的身份键。</summary>
    private async Task ImportInstances()
    {
        var instances = new InstanceRepository(context);
        foreach (var json in await context.Query<string>("SELECT payload FROM instances"))
        {
            var host = JsonSerializer.Deserialize<Instance>(json) ?? throw new InvalidDataException("旧版实例无法解析。");
            await instances.Save(host);
        }
    }

    /// <summary>仅在 SQLite 首次升级时导入旧表，保留原始修订号、时间、摘要与删除标记。</summary>
    private async Task ImportRevisions()
    {
        var rows = await context.Query<VersionRow>("""
            SELECT ns AS NamespaceId,grp AS GroupName,data_id AS DataId,kind,content,revision,modified,md5 AS Digest
            FROM revisions ORDER BY revision DESC
            """);
        var seen = new HashSet<string>();
        foreach (var r in rows)
        {
            var id = RecordKey.Config(context.Cluster, new(r.NamespaceId, r.GroupName, r.DataId));
            // 按修订号倒序，先登记该键再检查正文。最新行即使是删除标记，也必须阻止旧内容重新生效。
            var live = seen.Add(id) && r.Content is not null ? 1 : 0;
            await context.Execute("""
                INSERT INTO orbit_versions(revision,record_key,cluster_id,ns,grp,data_id,kind,content,modified,digest,live)
                VALUES(@Revision,@id,@cluster,@NamespaceId,@GroupName,@DataId,@Kind,@Content,@Modified,@Digest,@live)
                """, new { r.Revision, id, cluster = context.Cluster, r.NamespaceId, r.GroupName, r.DataId, r.Kind, r.Content,
                    r.Modified, r.Digest, live });
        }
    }
}
