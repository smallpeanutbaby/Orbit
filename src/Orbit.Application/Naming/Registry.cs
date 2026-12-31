using Orbit.Application.Abstractions;
using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;

namespace Orbit.Application.Naming;

/// <summary>组织注册、发现和续约。所有租约判断都使用本次会话的数据库时间。</summary>
public sealed class Registry(IOrbitStore store)
{
    /// <summary>一批最多处理的实例数。整批共用一个事务，数量过多会长时间占用命名空间的写锁。</summary>
    public const int BatchLimit = 100;

    /// <summary>注册要求键尚未使用，局部更新要求实例仍然存在，成功时返回本次事务写入的状态。</summary>
    public Task<Instance> Register(UserScope scope, InstanceKey key, InstancePatch patch,
        bool update, CancellationToken cancel, string? expectedState = null) =>
        store.Write(scope.ClusterId, key.Service.NamespaceId,
            db => Save(db, scope.Actor, new(key, patch, expectedState), update), cancel);

    /// <summary>按实例身份注销。没有存储记录时返回 false，不重复写入审计。</summary>
    public Task<bool> Remove(UserScope scope, InstanceKey key, CancellationToken cancel, string? expectedState = null) =>
        store.Write(scope.ClusterId, key.Service.NamespaceId, db => Remove(db, scope.Actor, key, expectedState), cancel);

    /// <summary>在一个事务内注册或更新多个实例，任何一项失败时整批不生效。</summary>
    /// <returns>按提交顺序返回写入后的实例。</returns>
    public Task<List<Instance>> RegisterAll(UserScope scope, IReadOnlyList<InstanceChange> changes, bool update,
        CancellationToken cancel) => Batch(scope, changes, (db, change) => Save(db, scope.Actor, change, update), cancel);

    /// <summary>在一个事务内注销多个实例，不存在的实例直接跳过。</summary>
    /// <returns>实际移除的数量。</returns>
    public async Task<int> RemoveAll(UserScope scope, IReadOnlyList<InstanceChange> changes, CancellationToken cancel) =>
        (await Batch(scope, changes, (db, change) => Remove(db, scope.Actor, change.Key, change.ExpectedState), cancel))
            .Count(removed => removed);

    private Task<List<T>> Batch<T>(UserScope scope, IReadOnlyList<InstanceChange> changes,
        Func<IWriteSession, InstanceChange, Task<T>> apply, CancellationToken cancel)
    {
        if (changes.Count is < 1 or > BatchLimit) throw Fault.Invalid($"每批需包含 1 至 {BatchLimit} 个实例。");
        var ns = changes[0].Key.Service.NamespaceId;
        if (changes.Any(change => change.Key.Service.NamespaceId != ns)) throw Fault.Invalid("同一批实例须属于同一命名空间。");
        if (changes.DistinctBy(change => change.Key).Count() != changes.Count) throw Fault.Invalid("本批实例重复。");
        return store.Write(scope.ClusterId, ns, async db =>
        {
            var results = new List<T>(changes.Count);
            foreach (var change in changes)
            {
                try { results.Add(await apply(db, change)); }
                // 指出是哪一项，调用方不必逐个重试。
                catch (Fault fault) { throw new Fault(fault.Code, $"第 {results.Count + 1} 项：{fault.Message}"); }
            }
            return results;
        }, cancel);
    }

    private static async Task<Instance> Save(IWriteSession db, string actor, InstanceChange change, bool update)
    {
        // 先排除尚未被后台移除的过期记录，以免旧实例挡住重新注册。
        var old = (await db.Host(change.Key))?.At(db.Now, db.Lease);
        if (update && old is null) throw new Fault(ErrorCode.InstanceNotFound, "实例不存在。");
        if (!update && old is not null) throw new Fault(ErrorCode.InstanceExists, "该实例已存在，请直接编辑。");
        CheckState(old, change.ExpectedState);
        var host = Instance.Apply(change.Key, update ? old : null, change.Patch, db.Now);
        await db.SaveInstance(host);
        await db.Audit(host.NamespaceId, old is null ? "instance.register" : "instance.update", Target(change.Key), actor);
        return host;
    }

    private static async Task<bool> Remove(IWriteSession db, string actor, InstanceKey key, string? expectedState)
    {
        var old = await db.Host(key);
        CheckState(old?.At(db.Now, db.Lease), expectedState);
        if (old is null) return false;
        await db.RemoveInstance(key);
        await db.Audit(key.Service.NamespaceId, "instance.delete", Target(key), actor);
        return true;
    }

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

    /// <summary>先剔除过期端点，再按可用区和可用性过滤，最终按地址和端口排序。</summary>
    public Task<Discovery> Discover(UserScope scope, ServiceKey key, InstanceFilter filter, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db =>
        {
            Instance[] hosts = [.. Active(await db.Hosts(key.NamespaceId, key), db)];
            // 没有失联的实例时阈值不起作用，省去一次查询。
            var settings = NeedsSettings(hosts)
                ? (await Settings(db, key.NamespaceId, key.GroupName, [key.ServiceName])).GetValueOrDefault(key.ServiceName) : null;
            var (items, guarded) = filter.Select(hosts, host => host, settings);
            return new Discovery([.. items.OrderBy(h => h.Ip).ThenBy(h => h.Port)], guarded);
        }, cancel);

    /// <summary>读取服务的设置，没有保存过时返回缺省值。</summary>
    public Task<ServiceSettings> Settings(UserScope scope, ServiceKey key, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db =>
            (await Settings(db, key.NamespaceId, key.GroupName, [key.ServiceName])).GetValueOrDefault(key.ServiceName)
                ?? ServiceSettings.Create(key, 0, null), cancel);

    /// <summary>保存服务设置。服务不需要已有实例，保存后就会出现在服务列表中。</summary>
    public Task<ServiceSettings> Configure(UserScope scope, ServiceSettings settings, CancellationToken cancel) =>
        store.Write(scope.ClusterId, settings.Service.NamespaceId, async db =>
        {
            await db.SaveServiceSettings(settings);
            await db.Audit(settings.Service.NamespaceId, "service.update", Target(settings.Service), scope.Actor);
            return settings;
        }, cancel);

    /// <summary>移除服务设置，恢复缺省值。实例不受影响。</summary>
    public Task<bool> Reset(UserScope scope, ServiceKey key, CancellationToken cancel) =>
        store.Write(scope.ClusterId, key.NamespaceId, async db =>
        {
            if (!await db.RemoveServiceSettings(key)) return false;
            await db.Audit(key.NamespaceId, "service.delete", Target(key), scope.Actor);
            return true;
        }, cancel);

    /// <summary>只有存在失联的实例时，保护阈值才可能改变结果。</summary>
    internal static bool NeedsSettings(IEnumerable<Instance> hosts) => hosts.Any(host => host.IsServing && !host.Healthy);

    internal static async Task<Dictionary<string, ServiceSettings>> Settings(IReadSession db, string ns, string group, string[] services) =>
        services.Length == 0 ? [] : (await db.ServiceSettings(ns, group, services))
            .ToDictionary(item => item.Service.ServiceName, StringComparer.Ordinal);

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
    private static string Target(InstanceKey k) => $"{Target(k.Service)}/{k.ClusterName}/{k.Ip}:{k.Port}";

    private static string Target(ServiceKey k) => $"{k.GroupName}/{k.ServiceName}";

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
