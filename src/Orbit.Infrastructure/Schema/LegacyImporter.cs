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
        long cursor = long.MinValue;
        while (true)
        {
            var batch = await context.Query<LegacyInstance>(
                "SELECT rowid AS Position,payload FROM instances WHERE rowid>@cursor ORDER BY rowid LIMIT 64", new { cursor });
            foreach (var item in batch)
            {
                var host = JsonSerializer.Deserialize<Instance>(item.Payload) ?? throw new InvalidDataException("旧版实例无法解析。");
                await instances.Save(host);
                cursor = item.Position;
            }
            if (batch.Count < 64) break;
        }
    }

    /// <summary>倒序按主键分批移动，不用 OFFSET。每一批延续前一批的最新版本判断。</summary>
    private async Task ImportRevisions()
    {
        long? cursor = null;
        while (true)
        {
            var rows = await context.Query<VersionRow>("""
                SELECT ns AS NamespaceId,grp AS GroupName,data_id AS DataId,kind,content,revision,modified,md5 AS Digest
                FROM revisions WHERE revision < COALESCE(@cursor, 9223372036854775807)
                  OR (@cursor IS NULL AND revision=9223372036854775807)
                ORDER BY revision DESC LIMIT 32
                """, new { cursor });
            foreach (var row in rows) await ImportRevision(row);
            if (rows.Count < 32) break;
            cursor = rows[^1].Revision;
        }
    }

    private async Task ImportRevision(VersionRow r)
    {
        var id = RecordKey.Config(context.Cluster, new(r.NamespaceId, r.GroupName, r.DataId));
        // 最先插入的是该键的最新行。使用数据库索引查找已导入的键，避免常驻一个全量键集合。
        var newer = await context.Scalar<int>("SELECT 1 FROM orbit_versions WHERE record_key=@id LIMIT 1", new { id });
        var live = newer == 0 && r.Content is not null ? 1 : 0;
        await context.Execute("""
            INSERT INTO orbit_versions(revision,record_key,cluster_id,ns,grp,data_id,kind,content,modified,digest,live)
            VALUES(@Revision,@id,@cluster,@NamespaceId,@GroupName,@DataId,@Kind,@Content,@Modified,@Digest,@live)
            """, new { r.Revision, id, cluster = context.Cluster, r.NamespaceId, r.GroupName, r.DataId, r.Kind, r.Content,
                r.Modified, r.Digest, live });
    }
}
