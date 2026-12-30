using Orbit.Application.Abstractions;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;

namespace Orbit.Application.Naming;

/// <summary>组织注册、发现和续约。所有租约判断都使用本次会话的数据库时间。</summary>
public sealed class Registry(IOrbitStore store)
{
    /// <summary>注册要求键尚未使用，局部更新要求实例仍然存在，成功时返回本次事务写入的状态。</summary>
    public Task<Instance> Register(UserScope scope, InstanceKey key, InstancePatch patch,
        bool update, CancellationToken cancel, string? expectedState = null) =>
        store.Write(scope.ClusterId, key.Service.NamespaceId, async db =>
        {
            // 先排除尚未被后台移除的过期记录，以免旧实例挡住重新注册。
            var old = (await db.Host(key))?.At(db.Now, db.Lease);
            if (update && old is null) throw new Fault(ErrorCode.InstanceNotFound, "实例不存在。");
            if (!update && old is not null) throw new Fault(ErrorCode.InstanceExists, "该实例已存在，请直接编辑。");
            CheckState(old, expectedState);
            var host = Instance.Apply(key, update ? old : null, patch, db.Now);
            await db.SaveInstance(host);
            await db.Audit(host.NamespaceId, old is null ? "instance.register" : "instance.update",
                Target(key), scope.Actor);
            return host;
        }, cancel);

    /// <summary>按实例身份注销。没有存储记录时返回 false，不重复写入审计。</summary>
    public Task<bool> Remove(UserScope scope, InstanceKey key, CancellationToken cancel, string? expectedState = null) =>
        store.Write(scope.ClusterId, key.Service.NamespaceId, async db =>
        {
            var old = await db.Host(key);
            CheckState(old?.At(db.Now, db.Lease), expectedState);
            if (old is null) return false;
            await db.RemoveInstance(key);
            await db.Audit(key.Service.NamespaceId, "instance.delete", Target(key), scope.Actor);
            return true;
        }, cancel);

    /// <summary>临时实例续约后恢复健康。持久实例只确认存在，过期或缺失时由客户端重新注册。</summary>
    public Task<int?> Renew(UserScope scope, InstanceKey key, CancellationToken cancel, string? expectedState = null) =>
        store.Write<int?>(scope.ClusterId, null, async db =>
        {
            var host = (await db.Host(key))?.At(db.Now, db.Lease);
            if (host is null) return null;
            CheckState(host, expectedState);
            // 心跳可能在等待行锁后才执行，较早打开的事务不应把心跳时间向前回拨。
            if (host.Ephemeral) await db.SaveInstance(host with { LastBeat = Math.Max(host.LastBeat, db.Now), Healthy = true });
            return db.Lease.BeatIntervalMs;
        }, cancel);

    /// <summary>查询单一端点。过期与从未注册使用相同的缺失语义。</summary>
    public Task<Instance> Get(UserScope scope, InstanceKey key, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db => (await db.Host(key))?.At(db.Now, db.Lease)
            ?? throw new Fault(ErrorCode.InstanceNotFound, "实例不存在或已过期。"), cancel);

    /// <summary>先剔除过期端点，再按服务集群和可用性过滤，最终按地址和端口排序。</summary>
    public Task<List<Instance>> Discover(UserScope scope, ServiceKey key, HashSet<string> clusters,
        bool healthyOnly, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db => Active(await db.Hosts(key.NamespaceId, key), db)
            .Where(h => (clusters.Count == 0 || clusters.Contains(h.ClusterName)) &&
                (!healthyOnly || h.IsAvailable())).OrderBy(h => h.Ip).ThenBy(h => h.Port).ToList(), cancel);

    /// <summary>服务目录在同一读事务内计算可见总数和当前页，不必加载实例元数据。</summary>
    public Task<ServicePage> Services(UserScope scope, ServiceFilter filter, CancellationToken cancel) =>
        store.Read(scope.ClusterId, db => db.Services(filter), cancel);

    /// <summary>对同一批实例使用同一时刻，保留尚未过期的不健康实例供管理端展示。</summary>
    internal static IEnumerable<Instance> Active(List<Instance> hosts, IReadSession db) =>
        hosts.Select(h => h.At(db.Now, db.Lease)).OfType<Instance>();

    // 读取、校验与变更处于同一个写事务。未传标记时不要求匹配之前的设置。
    private static void CheckState(Instance? current, string? expectedState)
    {
        if (expectedState is not null && expectedState != current?.StateTag)
            throw new Fault(ErrorCode.InstanceChanged, "实例设置已变化，请刷新后再提交。");
    }

    /// <summary>拼出便于阅读的审计目标。存储定位仍用结构化实例键。</summary>
    private static string Target(InstanceKey k) =>
        $"{k.Service.GroupName}/{k.Service.ServiceName}/{k.ClusterName}/{k.Ip}:{k.Port}";

    /// <summary>仅接收部署方配置的探活结果。重新取锁后校验实例代次，仅在状态发生变化时追加审计。</summary>
    public Task<bool> RecordHealth(string cluster, Instance observed, bool healthy, CancellationToken cancel) =>
        store.Write(cluster, observed.NamespaceId, async db =>
        {
            var host = await db.Host(observed.Identity());
            if (host is null || host.Ephemeral || host.LastBeat != observed.LastBeat ||
                host.StateTag != observed.StateTag || host.Healthy == healthy) return false;
            await db.SaveInstance(host with { Healthy = healthy });
            await db.Audit(host.NamespaceId, healthy ? "instance.recovered" : "instance.unhealthy",
                Target(host.Identity()), "system:health");
            return true;
        }, cancel);
}
