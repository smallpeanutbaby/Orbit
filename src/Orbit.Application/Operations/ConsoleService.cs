using Orbit.Application.Naming;

namespace Orbit.Application.Operations;

public sealed record Snapshot(List<Space> Spaces, Instance[] Instances, List<ConfigVersion> Configs,
    NodeView[] Nodes, List<AuditEntry> Events);

public sealed class ConsoleService(IOrbitStore store)
{
    public Task<Snapshot> Overview(UserScope scope, string ns, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db =>
        {
            var hosts = Registry.Active(await db.Hosts(ns), db).OrderBy(h => h.ServiceName)
                .ThenBy(h => h.GroupName).ThenBy(h => h.Ip).ThenBy(h => h.Port).ToArray();
            return new Snapshot(await db.Spaces(), hosts, await db.Configs(ns),
                (await db.Nodes()).Select(n => ClusterManager.View(n, db.Now)).ToArray(), await db.Events(ns));
        }, cancel);

    public Task<bool> SetSpace(UserScope scope, Space space, bool remove, CancellationToken cancel) =>
        store.Write(scope.ClusterId, space.NamespaceId, async db =>
        {
            var ns = space.NamespaceId;
            if (space.Description.Length > 400 || space.Description.Contains('\0'))
                throw Fault.Invalid("命名空间描述最长 400 个字符，不能包含空字符。");
            var exists = (await db.Spaces()).Any(s => s.NamespaceId == ns);
            if (remove)
            {
                if (ns == "public") throw Fault.Conflict("不能删除默认命名空间。");
                if (!exists) throw Fault.Missing("命名空间不存在。");
                if (await db.ContainsData(ns)) throw Fault.Conflict("请先清空该命名空间中的服务与配置。");
                await db.DropSpace(ns);
            }
            else await db.PutSpace(space);
            await db.Audit(ns, remove ? "namespace.delete" : exists ? "namespace.update" : "namespace.create",
                ns, scope.Actor);
            return true;
        }, cancel);
}
