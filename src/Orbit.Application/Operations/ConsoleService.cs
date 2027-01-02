using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Naming;
using Orbit.Domain.Identity;
using Orbit.Domain.Namespaces;

namespace Orbit.Application.Operations;

/// <summary>组合分属多个业务模块的只读数据，为控制台提供一致的概览。</summary>
public sealed class ConsoleService(IOrbitStore store)
{
    /// <summary>在同一读事务内按资源授权裁剪结果，配置概览只读取元数据，非管理员不加载节点及审计。</summary>
    public Task<Snapshot> Overview(UserScope scope, string ns, Permissions permissions, CancellationToken cancel,
        bool compact = false) =>
        store.Read(scope.ClusterId, async db =>
        {
            var spaces = await db.Spaces();
            if (!permissions.FullAccess)
            {
                // 已授权但尚未写入数据的空间也应可选。仅构造选择项，不向存储写入空间记录。
                spaces = spaces.Where(s => permissions.AllowsNamespace(s.NamespaceId))
                    .Concat(permissions.Grants.Select(g => new Space(g.NamespaceId, "")))
                    .DistinctBy(s => s.NamespaceId).OrderBy(s => s.NamespaceId, StringComparer.Ordinal).ToList();
            }
            var admin = permissions.Role == "admin";
            NodeView[] nodes = admin ? (await db.Nodes()).Select(n => ClusterManager.View(n, db.Now)).ToArray() : [];
            // 权限和空间选择器共用精简快照。跳过三次资源查询，保留节点页所需的成员信息。
            if (compact) return new Snapshot(spaces, [], [], nodes, [], [], []);
            var hosts = Registry.Active(await db.Hosts(ns), db)
                .Where(h => permissions.Allows(h.Identity().Service)).OrderBy(h => h.ServiceName)
                .ThenBy(h => h.GroupName).ThenBy(h => h.Ip).ThenBy(h => h.Port).ToArray();
            var configs = (await db.ConfigMetadata(ns))
                .Where(c => permissions.AllowsMetadata(new(c.NamespaceId, c.Group, c.Key))).ToList();
            var services = (await db.ServiceSettings(ns)).Where(item => permissions.Allows(item.Service)).ToList();
            var overrides = Registry.Sorted((await db.Overrides(ns)).Where(item => permissions.Allows(item.Key.Service)));
            return new Snapshot(spaces, hosts, configs, nodes, admin ? await db.Events(ns) : [], services, overrides);
        }, cancel);
}
