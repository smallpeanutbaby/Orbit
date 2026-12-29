using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Naming;

namespace Orbit.Application.Operations;

/// <summary>组合分属多个业务模块的只读数据，为控制台提供一致的概览。</summary>
public sealed class ConsoleService(IOrbitStore store)
{
    /// <summary>在同一读事务内构造控制台所需数据，避免各列表来自不同快照。</summary>
    public Task<Snapshot> Overview(UserScope scope, string ns, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db =>
        {
            var hosts = Registry.Active(await db.Hosts(ns), db).OrderBy(h => h.ServiceName)
                .ThenBy(h => h.GroupName).ThenBy(h => h.Ip).ThenBy(h => h.Port).ToArray();
            return new Snapshot(await db.Spaces(), hosts, await db.Configs(ns),
                (await db.Nodes()).Select(n => ClusterManager.View(n, db.Now)).ToArray(), await db.Events(ns));
        }, cancel);
}
