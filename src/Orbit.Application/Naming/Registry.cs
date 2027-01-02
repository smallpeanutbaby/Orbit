using Orbit.Application.Abstractions;
using Orbit.Application.Caching;
using Orbit.Application.Merging;
using Orbit.Application.Outage;
using Orbit.Application.Streaming;
using Orbit.Domain.Auditing;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;

namespace Orbit.Application.Naming;

/// <summary>
/// 组织注册、发现和续约。所有租约判断都使用本次会话的数据库时间。
/// 同时到达的续约合并为一个事务，同一命名空间同时到达的注册、更新和注销也合并为一个事务，
/// 同一分组同时到达的服务查询同样共用一个事务，每次调用仍得到各自的结果。
/// </summary>
/// <param name="store">数据库。</param>
/// <param name="cache">最近读过的实例列表。</param>
/// <param name="live">数据库中断时改用内存登记，没有提供时请求随数据库一起失败。</param>
public sealed class Registry(IOrbitStore store, ReadCache? cache = null, RegistryStore? live = null)
{
    /// <summary>一个事务最多写入的实例数，也是批量接口的上限。数量过多会长时间占用命名空间的写锁。</summary>
    public const int BatchLimit = 100;

    // 续约不使用命名空间的写锁，可以一次处理更多实例。
    private const int BeatLimit = 500;

    private const int QueryLimit = 200;

    // 同时执行的查询批数。再多只会让每批变小，数据库的开销随之增加。
    private const int QueryLanes = 2;

    private static readonly InstancePatch Nothing = new(null, null, null, null, null);

    private enum Operation { Register, Update, Remove, Override, Restore }

    private sealed record Write(Operation Operation, string Actor, InstanceChange Change, CancellationToken Cancel);

    private readonly MergedCalls<string, (InstanceKey Key, string? ExpectedState), int?> _beats =
        new((cluster, beats, cancel) => RenewAll(live ?? store, cluster, beats, cancel), BeatLimit);

    private readonly MergedCalls<(string Cluster, string NamespaceId), Write, Instance> _writes =
        new(async (target, writes, cancel) => await Apply(live ?? store, target.Cluster, target.NamespaceId, writes, results => results, cancel), BatchLimit);

    private readonly MergedCalls<(string Cluster, string NamespaceId, string Group), (ServiceKey Service, InstanceFilter Filter, CacheTicket? Ticket), Discovery> _queries =
        new((target, items, cancel) => (live ?? store).Read(target.Cluster, db => Discover(db, items, cache), cancel), QueryLimit, QueryLanes);

    /// <summary>注册要求键尚未使用，局部更新要求实例仍然存在，成功时返回本次事务写入的状态。</summary>
    public async Task<Instance> Register(UserScope scope, InstanceKey key, InstancePatch patch,
        bool update, CancellationToken cancel, string? expectedState = null) =>
        (await _writes.Run((scope.ClusterId, key.Service.NamespaceId),
            new(update ? Operation.Update : Operation.Register, scope.Actor, new(key, patch, expectedState), cancel), cancel))!;

    /// <summary>按实例身份注销。没有存储记录时返回 false，不重复写入审计。</summary>
    public async Task<bool> Remove(UserScope scope, InstanceKey key, CancellationToken cancel, string? expectedState = null) =>
        await _writes.Run((scope.ClusterId, key.Service.NamespaceId),
            new(Operation.Remove, scope.Actor, new(key, Nothing, expectedState), cancel), cancel) is not null;

    /// <summary>在一个事务内注册或更新多个实例，任何一项失败时整批不生效。</summary>
    /// <returns>按提交顺序返回写入后的实例。</returns>
    public async Task<List<Instance>> RegisterAll(UserScope scope, IReadOnlyList<InstanceChange> changes, bool update,
        CancellationToken cancel) => (await Batch(scope, changes, update ? Operation.Update : Operation.Register, cancel)).ConvertAll(host => host!);

    /// <summary>在一个事务内注销多个实例，不存在的实例直接跳过。</summary>
    /// <returns>实际移除的数量。</returns>
    public async Task<int> RemoveAll(UserScope scope, IReadOnlyList<InstanceChange> changes, CancellationToken cancel) =>
        (await Batch(scope, changes, Operation.Remove, cancel)).Count(removed => removed is not null);

    /// <summary>
    /// 保存一批运维设置并立即生效。实例不存在时只保存设置，等它注册后生效。没有填写的字段保留原来的覆盖。
    /// </summary>
    /// <returns>按提交顺序返回生效后的实例，不存在的实例为空。</returns>
    public Task<List<Instance?>> Override(UserScope scope, IReadOnlyList<InstanceChange> changes, CancellationToken cancel) =>
        Batch(scope, changes, Operation.Override, cancel);

    /// <summary>撤销一批运维设置，实例恢复为应用自己提交的值。没有运维设置的实例不变。</summary>
    /// <returns>按提交顺序返回恢复后的实例，不存在的实例为空。</returns>
    public Task<List<Instance?>> Restore(UserScope scope, IReadOnlyList<InstanceChange> changes, CancellationToken cancel) =>
        Batch(scope, changes, Operation.Restore, cancel);

    /// <summary>列出命名空间或一个服务的运维设置，包括目前没有注册的实例。</summary>
    public Task<List<InstanceOverride>> Overrides(UserScope scope, string ns, ServiceKey? service, CancellationToken cancel) =>
        store.Read(scope.ClusterId, async db => Sorted(await db.Overrides(ns, service)), cancel);

    /// <summary>各数据库的返回顺序不同，展示前按服务和地址排列。</summary>
    internal static List<InstanceOverride> Sorted(IEnumerable<InstanceOverride> items) =>
    [
        .. items.OrderBy(item => item.Key.Service.GroupName, StringComparer.Ordinal).ThenBy(item => item.Key.Service.ServiceName, StringComparer.Ordinal)
            .ThenBy(item => item.Key.Ip, StringComparer.Ordinal).ThenBy(item => item.Key.Port).ThenBy(item => item.Key.ClusterName, StringComparer.Ordinal)
    ];

    private Task<List<Instance?>> Batch(UserScope scope, IReadOnlyList<InstanceChange> changes, Operation operation,
        CancellationToken cancel)
    {
        if (changes.Count is < 1 or > BatchLimit) throw Fault.Invalid($"每批需包含 1 至 {BatchLimit} 个实例。");
        var ns = changes[0].Key.Service.NamespaceId;
        if (changes.Any(change => change.Key.Service.NamespaceId != ns)) throw Fault.Invalid("同一批实例须属于同一命名空间。");
        if (changes.DistinctBy(change => change.Key).Count() != changes.Count) throw Fault.Invalid("本批实例重复。");
        // 运维设置只保存在数据库中，中断期间不能修改。
        IOrbitStore target = operation is Operation.Override or Operation.Restore ? store : live ?? store;
        return Apply(target, scope.ClusterId, ns, [.. changes.Select(change => new Write(operation, scope.Actor, change, default))], results =>
        {
            // 抛出后整个事务回滚。指出是哪一项，调用方不必逐个重试。
            var failed = Array.FindIndex(results, result => result.Error is not null);
            if (failed >= 0) throw new Fault(results[failed].Error!.Code, $"第 {failed + 1} 项：{results[failed].Error!.Message}");
            return results.Select(result => result.Value).ToList();
        }, cancel);
    }

    // 先一次读取并锁定涉及的实例，按顺序算出每一项的结果，再成批写入。业务错误只影响所在的一项。
    private static Task<T> Apply<T>(IOrbitStore store, string cluster, string ns, IReadOnlyList<Write> writes,
        Func<Outcome<Instance>[], T> finish, CancellationToken cancel)
    {
        InstanceKey[] keys = [.. writes.Select(write => write.Change.Key).Distinct()];
        return store.Write(cluster, ns, async db => finish(await Apply(db, writes, keys)), cancel, new(Instances: keys));
    }

    private static async Task<Outcome<Instance>[]> Apply(IWriteSession db, IReadOnlyList<Write> writes, InstanceKey[] keys)
    {
        var stored = (await db.LockInstances(keys))
            .ToDictionary(host => host.Identity());
        var covers = (await db.Overrides(keys)).ToDictionary(item => item.Key);
        // 同一实例可能在一批中出现多次，后面的操作须看到前面的结果。空值表示已经移除。
        var changed = new Dictionary<InstanceKey, Instance?>();
        var covered = new Dictionary<InstanceKey, InstanceOverride?>();
        var audit = new List<AuditItem>(writes.Count);
        var results = new Outcome<Instance>[writes.Count];
        for (var i = 0; i < writes.Count; i++)
        {
            var (operation, actor, change, cancel) = writes[i];
            // 等待写锁期间，调用方可能已经超时断开。此时再写入会留下没有人续约的实例。
            if (cancel.IsCancellationRequested) continue;
            var old = changed.TryGetValue(change.Key, out var latest) ? latest : stored.GetValueOrDefault(change.Key);
            var cover = covered.TryGetValue(change.Key, out var edited) ? edited : covers.GetValueOrDefault(change.Key);
            try
            {
                var (name, host, next) = operation switch
                {
                    Operation.Remove => Remove(old, change, cover, db),
                    Operation.Override => Cover(old, change, cover, actor, db),
                    Operation.Restore => Reveal(old, change, cover, db),
                    _ => Save(old, change, operation == Operation.Update, cover, db)
                };
                if (name is not null)
                {
                    if (operation == Operation.Remove) changed[change.Key] = null;
                    else if (host is not null) changed[change.Key] = host;
                    if (!ReferenceEquals(next, cover)) covered[change.Key] = next;
                    audit.Add(new(name, Target(change.Key), actor));
                }
                results[i] = new(host, null);
            }
            catch (Fault fault) { results[i] = new(null, fault); }
        }
        await db.AddInstances([.. changed.Values.OfType<Instance>().Where(host => !stored.ContainsKey(host.Identity()))]);
        foreach (var host in changed.Values.OfType<Instance>().Where(host => stored.ContainsKey(host.Identity())))
            await db.SaveInstance(host);
        await db.RemoveInstances([.. changed.Where(pair => pair.Value is null && stored.ContainsKey(pair.Key)).Select(pair => pair.Key)]);
        foreach (var item in covered.Values.OfType<InstanceOverride>()) await db.SaveOverride(item);
        await db.RemoveOverrides([.. covered.Where(pair => pair.Value is null).Select(pair => pair.Key)]);
        await db.Audit(writes[0].Change.Key.Service.NamespaceId, audit);
        return results;
    }

    // 运维设置优先于应用提交的值。应用的值另外保存，撤销运维设置时恢复。
    private static (string? Audit, Instance? Host, InstanceOverride? Cover) Save(Instance? stored, InstanceChange change, bool update,
        InstanceOverride? cover, IReadSession db)
    {
        // 先排除尚未被后台移除的过期记录，以免旧实例挡住重新注册。
        var old = stored?.At(db.Now, db.Lease);
        if (update && old is null) throw new Fault(ErrorCode.InstanceNotFound, "实例不存在。");
        if (!update && old is not null) throw new Fault(ErrorCode.InstanceExists, "该实例已存在，请直接编辑。");
        CheckState(old, change.ExpectedState);
        var name = old is null ? "instance.register" : "instance.update";
        var host = Instance.Apply(change.Key, old is null || cover is null ? old : cover.Reveal(old), change.Patch, db.Now);
        if (db.IsCopy && !(host.Ephemeral && old?.Ephemeral != false)) throw Refused();
        return cover is null ? (name, host, null) : (name, cover.Cover(host), cover with { Own = OwnSettings.Of(host) });
    }

    // 注销不影响运维设置，实例以后重新注册时仍然有效。
    private static (string? Audit, Instance? Host, InstanceOverride? Cover) Remove(Instance? stored, InstanceChange change,
        InstanceOverride? cover, IReadSession db)
    {
        CheckState(stored?.At(db.Now, db.Lease), change.ExpectedState);
        if (db.IsCopy && stored is { Ephemeral: false }) throw Refused();
        return (stored is null ? null : "instance.delete", stored, cover);
    }

    private static Fault Refused() => new(ErrorCode.StorageUnavailable, "数据库暂不可用，持久实例要等恢复后才能修改。");

    private static (string? Audit, Instance? Host, InstanceOverride? Cover) Cover(Instance? stored, InstanceChange change,
        InstanceOverride? cover, string actor, IReadSession db)
    {
        var old = stored?.At(db.Now, db.Lease);
        CheckState(old, change.ExpectedState);
        var next = InstanceOverride.Merge(change.Key, cover, change.Patch, actor, db.Now);
        if (old is null) return ("instance.override", null, next);
        var own = cover?.Reveal(stored!) ?? stored!;
        return ("instance.override", next.Cover(own), next with { Own = OwnSettings.Of(own) });
    }

    private static (string? Audit, Instance? Host, InstanceOverride? Cover) Reveal(Instance? stored, InstanceChange change,
        InstanceOverride? cover, IReadSession db)
    {
        var old = stored?.At(db.Now, db.Lease);
        CheckState(old, change.ExpectedState);
        return cover is null ? (null, old, null) : ("instance.restore", old is null ? null : cover.Reveal(stored!), null);
    }

    /// <summary>临时实例续约后恢复健康。持久实例只确认存在，过期或缺失时由客户端重新注册。</summary>
    public async Task<int?> Renew(UserScope scope, InstanceKey key, CancellationToken cancel, string? expectedState = null) =>
        await _beats.Run(scope.ClusterId, (key, expectedState), cancel)
            // 合并时没有找到的实例可能正被其他事务修改。单独等待并确认，不拖慢同一批的其他实例。
            ?? await (live ?? store).Write<int?>(scope.ClusterId, null, async db =>
            {
                var host = (await db.Host(key))?.At(db.Now, db.Lease);
                if (host is null) return null;
                CheckState(host, expectedState);
                if (host.Ephemeral) await db.RenewInstances([key]);
                return db.Lease.BeatIntervalMs;
            }, cancel);

    // 只处理没有被其他事务锁住的实例。持有行锁时从不等待其他行锁，因此不会与注册、清理或其他节点的续约死锁。
    private static Task<IReadOnlyList<Outcome<int?>>> RenewAll(IOrbitStore store, string cluster,
        IReadOnlyList<(InstanceKey Key, string? ExpectedState)> beats, CancellationToken cancel)
    {
        InstanceKey[] keys = [.. beats.Select(beat => beat.Key).Distinct()];
        return store.Write<IReadOnlyList<Outcome<int?>>>(cluster, null, async db =>
        {
            var hosts = (await db.LockFreeInstances(keys))
                .Select(host => host.At(db.Now, db.Lease)).OfType<Instance>().ToDictionary(host => host.Identity());
            var renewed = new HashSet<InstanceKey>();
            var results = new Outcome<int?>[beats.Count];
            for (var i = 0; i < beats.Count; i++)
            {
                var (key, expectedState) = beats[i];
                if (!hosts.TryGetValue(key, out var host)) continue;
                try
                {
                    CheckState(host, expectedState);
                    if (host.Ephemeral) renewed.Add(key);
                    results[i] = new(db.Lease.BeatIntervalMs, null);
                }
                catch (Fault fault) { results[i] = new(null, fault); }
            }
            await db.RenewInstances(renewed);
            return results;
        }, cancel, new(FreeInstances: keys));
    }

    /// <summary>查询单一端点。过期与从未注册使用相同的缺失语义。</summary>
    public Task<Instance> Get(UserScope scope, InstanceKey key, CancellationToken cancel) =>
        (live ?? store).Read(scope.ClusterId, async db => (await db.Host(key))?.At(db.Now, db.Lease)
            ?? throw new Fault(ErrorCode.InstanceNotFound, "实例不存在或已过期。"), cancel);

    /// <summary>先剔除过期端点，再按可用区和可用性过滤，最终按地址和端口排序。</summary>
    /// <param name="scope">操作者和目标集群。</param>
    /// <param name="key">服务。</param>
    /// <param name="filter">可用区和可用状态的筛选条件。</param>
    /// <param name="cancel">随请求取消。</param>
    /// <param name="recent">是否可以使用内存中 1 秒内核对过的列表。</param>
    public async Task<Discovery> Discover(UserScope scope, ServiceKey key, InstanceFilter filter, CancellationToken cancel, bool recent = false)
    {
        // 内存中的实例都是健康的，保护阈值不起作用。
        if (recent && cache?.Hosts(scope.ClusterId, key) is { } hosts)
            return new(filter.Select(hosts, item => item.Host, null).Items, false);
        using var ticket = recent ? cache?.Begin(scope.ClusterId, key) : null;
        return (await _queries.Run((scope.ClusterId, key.NamespaceId, key.GroupName), (key, filter, ticket), cancel))!;
    }

    // 一次取得同一分组内涉及的全部服务，查询条件相同的调用共用一份结果。
    private static async Task<IReadOnlyList<Outcome<Discovery>>> Discover(IReadSession db,
        IReadOnlyList<(ServiceKey Service, InstanceFilter Filter, CacheTicket? Ticket)> items, ReadCache? cache)
    {
        var (ns, group, _) = items[0].Service;
        string[] names = [.. items.Select(item => item.Service.ServiceName).Distinct()];
        var hosts = Active(await db.Hosts(ns, group, names), db).OrderBy(host => host.Ip).ThenBy(host => host.Port)
            .GroupBy(host => host.ServiceName).ToDictionary(service => service.Key,
                service => service.Select(host => new ServiceItem(host, host.StateTag)).ToArray());
        // 没有失联的实例时阈值不起作用，省去一次查询。
        var settings = await Settings(db, ns, group,
            [.. hosts.Where(service => NeedsSettings(service.Value.Select(item => item.Host))).Select(service => service.Key)]);
        var found = new Dictionary<(string, string), Discovery>();
        var kept = new Dictionary<string, (CacheTicket, Action)>(StringComparer.Ordinal);
        Outcome<Discovery>[] results = [.. items.Select(item =>
        {
            var name = item.Service.ServiceName;
            var all = hosts.GetValueOrDefault(name) ?? [];
            // 失联的实例随时可能续约恢复，续约不留审计，恢复或过期之前每次都读取数据库。
            if (item.Ticket is { } ticket && all.Length > 0 && !kept.ContainsKey(name) && all.All(entry => entry.Host.Healthy))
                kept[name] = (ticket, () => cache!.Keep(ticket, all,
                    FeedTopic.NextCheck([.. all.Select(entry => entry.Host)], db.Lease, db.Now) - db.Now));
            if (!found.TryGetValue((name, item.Filter.Key), out var result))
            {
                var (selected, guarded) = item.Filter.Select(all, entry => entry.Host, settings.GetValueOrDefault(name));
                found[(name, item.Filter.Key)] = result = new(selected, guarded);
            }
            return new Outcome<Discovery>(result, null);
        })];
        await ReadCache.Keep(db, kept.Values);
        return results;
    }

    /// <summary>列出命名空间内的全部服务，可能包含实例已经过期的服务。</summary>
    public Task<List<ServiceKey>> Names(UserScope scope, string namespaceId, CancellationToken cancel) =>
        (live ?? store).Read(scope.ClusterId, db => db.ServiceNames(namespaceId), cancel);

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
        (live ?? store).Read(scope.ClusterId, db => db.Services(filter), cancel);

    /// <summary>对同一批实例使用同一时刻，保留尚未过期的不健康实例供管理端展示。</summary>
    internal static IEnumerable<Instance> Active(IEnumerable<Instance> hosts, IReadSession db) =>
        hosts.Select(h => h.At(db.Now, db.Lease)).OfType<Instance>();

    // 读取、校验与变更处于同一个写事务。未传标记时不要求匹配之前的设置。
    private static void CheckState(Instance? current, string? expectedState)
    {
        if (expectedState is not null && expectedState != current?.StateTag)
            throw new Fault(ErrorCode.InstanceChanged, "实例设置已变化，请刷新后再提交。");
    }

    /// <summary>拼出便于阅读的审计目标。存储定位仍用结构化实例键。</summary>
    internal static string Target(InstanceKey k) => $"{Target(k.Service)}/{k.ClusterName}/{k.Ip}:{k.Port}";

    internal static string Target(ServiceKey k) => $"{k.GroupName}/{k.ServiceName}";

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
