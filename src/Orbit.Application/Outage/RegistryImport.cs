using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
using Orbit.Domain.Auditing;
using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>把中断期间的变更写入数据库。多个节点可以重复写入同一批变更，结果相同。</summary>
internal static class RegistryImport
{
    // 主备切换可能丢失最后的审计记录，之后的编号会从较小的值继续。
    private const long LostEvents = 10_000;

    /// <summary>在一个事务内写入同一命名空间的变更，已经被更新的变更取代的直接跳过。</summary>
    /// <param name="store">数据库。</param>
    /// <param name="cluster">服务端集群。</param>
    /// <param name="changes">同一命名空间的变更，每个实例最多一项。</param>
    /// <param name="mark">中断前该空间最后一次变更的编号。</param>
    /// <param name="ct">取消写入。</param>
    internal static Task<bool> Run(IOrbitStore store, string cluster, IReadOnlyList<RegistryChange> changes, long mark, CancellationToken ct)
    {
        var ns = changes[0].Key.Service.NamespaceId;
        InstanceKey[] keys = [.. changes.Select(change => change.Key)];
        return store.Write(cluster, ns, async db =>
        {
            var stored = (await db.LockInstances(keys)).ToDictionary(host => host.Identity());
            var covers = (await db.Overrides(keys)).ToDictionary(cover => cover.Key);
            var latest = await db.ChangeTimes(ns, Math.Max(0, mark - LostEvents), changes.Min(change => change.Time));
            var (added, removed, renewed) = (new List<Instance>(), new List<InstanceKey>(), new List<InstanceKey>());
            var audit = new List<AuditItem>();
            foreach (var change in changes)
            {
                if (latest.GetValueOrDefault(change.Target) > change.Time) continue;
                var old = stored.GetValueOrDefault(change.Key);
                // 持久实例以数据库为准。
                if (old is { Ephemeral: false }) continue;
                if (change.Own is not { } own)
                {
                    if (old is null) continue;
                    removed.Add(change.Key);
                }
                else
                {
                    var host = change.Instance(own, db.Now);
                    var cover = covers.GetValueOrDefault(change.Key);
                    if (cover is not null) host = cover.Cover(host);
                    // 写入时实例仍在续约，租约从现在重新开始。
                    if (old?.At(db.Now, db.Lease) is { } current && current.StateTag == host.StateTag)
                    {
                        renewed.Add(change.Key);
                        continue;
                    }
                    if (old is null) added.Add(host);
                    else await db.SaveInstance(host);
                    if (cover is not null) await db.SaveOverride(cover with { Own = own });
                }
                audit.Add(new(change.Action, change.Target, change.Actor));
            }
            await db.AddInstances(added);
            await db.RemoveInstances(removed);
            await db.RenewInstances(renewed);
            await db.Audit(ns, audit);
            return true;
        }, ct, new(Instances: keys));
    }
}
