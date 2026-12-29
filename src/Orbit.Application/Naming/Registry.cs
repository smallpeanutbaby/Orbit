namespace Orbit.Application.Naming;

public sealed class Registry(IOrbitStore store)
{
    public Task<LeasePolicy> Policy(UserScope scope, CancellationToken cancel) =>
        store.Read(scope.ClusterId, db => Task.FromResult(db.Lease), cancel);

    public Task<bool> Register(UserScope scope, InstanceKey key, InstancePatch patch,
        bool update, bool createOnly, CancellationToken cancel) =>
        store.Write(scope.ClusterId, key.Service.NamespaceId, async db =>
        {
            var old = (await db.Host(key))?.At(db.Now, db.Lease);
            if (update && old is null) throw Fault.Missing("实例不存在。");
            if (!update && createOnly && old is not null) throw Fault.Conflict("该实例已存在，请直接编辑。");
            var host = Instance.Apply(key, update ? old : null, patch, db.Now);
            await db.SaveInstance(host);
            await db.Audit(host.NamespaceId, old is null ? "instance.register" : "instance.update",
                Target(key), scope.Actor);
            return true;
        }, cancel);

    public Task<bool> Remove(UserScope scope, InstanceKey key, CancellationToken cancel) =>
        store.Write(scope.ClusterId, key.Service.NamespaceId, async db =>
        {
            if (await db.Host(key) is null) return false;
            await db.RemoveInstance(key);
            await db.Audit(key.Service.NamespaceId, "instance.delete", Target(key), scope.Actor);
            return true;
        }, cancel);

    public Task<bool> Beat(UserScope scope, InstanceKey key, CancellationToken cancel) =>
        store.Write(scope.ClusterId, null, async db =>
        {
            var host = (await db.Host(key))?.At(db.Now, db.Lease);
            if (host is null) return false;
            if (host.Ephemeral) await db.SaveInstance(host with { LastBeat = Math.Max(host.LastBeat, db.Now), Healthy = true });
            return true;
        }, cancel);

    public Task<Instance> Get(UserScope scope, InstanceKey key, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db => (await db.Host(key))?.At(db.Now, db.Lease)
            ?? throw Fault.Missing("实例不存在或已过期。"), cancel);

    public Task<List<Instance>> Discover(UserScope scope, ServiceKey key, HashSet<string> clusters,
        bool healthyOnly, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db => Active(await db.Hosts(key.NamespaceId, key), db)
            .Where(h => (clusters.Count == 0 || clusters.Contains(h.ClusterName)) &&
                (!healthyOnly || h.IsAvailable())).OrderBy(h => h.Ip).ThenBy(h => h.Port).ToList(), cancel);

    public Task<string[]> Services(UserScope scope, string ns, string group, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db => Active(await db.Hosts(ns), db)
            .Where(h => h.GroupName == group).Select(h => h.ServiceName).Distinct()
            .Order(StringComparer.Ordinal).ToArray(), cancel);

    internal static IEnumerable<Instance> Active(List<Instance> hosts, IReadSession db) =>
        hosts.Select(h => h.At(db.Now, db.Lease)).OfType<Instance>();

    private static string Target(InstanceKey k) =>
        $"{k.Service.GroupName}/{k.Service.ServiceName}/{k.ClusterName}/{k.Ip}:{k.Port}";
}
