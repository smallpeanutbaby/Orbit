using Orbit.Application.Abstractions;
using Orbit.Application.Naming;
using Orbit.Application.Outage;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>成批读取订阅目标的当前内容。同一类目标共用一个事务，查询次数不随目标数量增长。</summary>
internal static class FeedReader
{
    // 各数据库对参数数量的限制不同，SQL Server 最多 2100 个。
    private const int BatchSize = 500;

    /// <summary>读取指定名称的服务，没有实例的服务对应空列表。</summary>
    internal static async Task<Dictionary<StreamTarget, StreamSnapshot>> Services(IReadSession db, IEnumerable<FeedTopic> topics)
    {
        var states = new Dictionary<StreamTarget, StreamSnapshot>();
        foreach (var scope in topics.Select(topic => topic.Target).GroupBy(target => (target.NamespaceId, target.Group)))
            foreach (var batch in scope.Chunk(BatchSize))
            {
                var hosts = await db.Hosts(scope.Key.NamespaceId, scope.Key.Group, [.. batch.Select(target => target.Name)]);
                var services = await Group(db, scope.Key.NamespaceId, scope.Key.Group, hosts);
                foreach (var target in batch) states[target] = services.GetValueOrDefault(target.Name) ?? new([]);
            }
        return states;
    }

    /// <summary>读取符合模式的全部服务。同一分组的多个模式共用一次查询，再分别挑选。</summary>
    internal static async Task<Dictionary<StreamTarget, StreamSnapshot>> ServicePatterns(IReadSession db, IEnumerable<FeedTopic> topics,
        Dictionary<string, long> cursors, long now)
    {
        var states = new Dictionary<StreamTarget, StreamSnapshot>();
        foreach (var scope in topics.GroupBy(topic => (topic.Target.NamespaceId, topic.Target.Group)))
        {
            var (ns, group) = scope.Key;
            var plans = scope.Select(topic => (Topic: topic, Names: topic.Expiring(cursors.GetValueOrDefault(ns), now))).ToArray();
            FeedTopic[] complete = [.. plans.Where(plan => plan.Names is null).Select(plan => plan.Topic)];
            List<Instance> hosts = complete.Length > 0 ? await db.HostsByPrefix(ns, group, CommonPrefix(complete)) : [];
            // 其余模式只刷新到达租约边界的服务，一个实例失联时不必反复读取整个分组。
            foreach (var names in plans.SelectMany(plan => plan.Names ?? []).Distinct(StringComparer.Ordinal).Chunk(BatchSize))
                hosts.AddRange(await db.Hosts(ns, group, names));
            var services = await Group(db, ns, group, hosts.DistinctBy(host => host.Identity()));
            foreach (var (topic, names) in plans)
            {
                var known = topic.Members;
                var read = services.Where(service => names?.Contains(service.Key) ?? topic.Pattern!.Matches(service.Key))
                    .Select(service => KeyValuePair.Create(service.Key,
                        topic.IsRequested ? service.Value : service.Value.Keep(known.GetValueOrDefault(service.Key))));
                states[topic.Target] = Combine(names is null ? read : known.ExceptBy(names, member => member.Key).Concat(read),
                    partial: names is not null);
            }
        }
        return states;
    }

    // 每个至少有一个未过期实例的服务对应一份快照。
    private static async Task<Dictionary<string, StreamSnapshot>> Group(IReadSession db, string ns, string group, IEnumerable<Instance> hosts)
    {
        var services = Registry.Active(hosts, db).ToLookup(host => host.ServiceName, StringComparer.Ordinal);
        var settings = new Dictionary<string, ServiceSettings>(StringComparer.Ordinal);
        foreach (var names in services.Where(Registry.NeedsSettings).Select(service => service.Key).Chunk(BatchSize))
            foreach (var (name, item) in await Registry.Settings(db, ns, group, names)) settings[name] = item;
        return services.ToDictionary(service => service.Key, service =>
        {
            // SDK 应用增量后按同样的规则排序，所有订阅者看到的顺序一致。
            Instance[] active = [.. service.OrderBy(host => host.Ip, StringComparer.Ordinal).ThenBy(host => host.Port)
                .ThenBy(host => host.ClusterName, StringComparer.Ordinal)];
            return new StreamSnapshot(active, Settings: settings.GetValueOrDefault(service.Key))
                .CheckAt(FeedTopic.NextCheck(active, db.Lease, db.Now));
        }, StringComparer.Ordinal);
    }

    /// <summary>读取指定配置的修订号和灰度，不存在的配置修订号为零。</summary>
    internal static async Task<Dictionary<StreamTarget, StreamSnapshot>> Configs(IReadSession db, IEnumerable<FeedTopic> topics)
    {
        var states = new Dictionary<StreamTarget, StreamSnapshot>();
        foreach (var batch in topics.Select(topic => topic.Target).Chunk(BatchSize))
        {
            ConfigKey[] keys = [.. batch.Select(target => new ConfigKey(target.NamespaceId, target.Group, target.Name))];
            var revisions = await db.Revisions(keys);
            var canaries = (await db.Releases.Canaries(keys)).ToLookup(canary => canary.Key);
            foreach (var (target, key) in batch.Zip(keys))
                states[target] = new([], revisions.GetValueOrDefault(key), CanarySet.Of(canaries[key]));
        }
        return states;
    }

    /// <summary>读取符合模式的全部配置，已删除的配置不包括在内。</summary>
    internal static async Task<Dictionary<StreamTarget, StreamSnapshot>> ConfigPatterns(IReadSession db, IEnumerable<FeedTopic> topics)
    {
        var states = new Dictionary<StreamTarget, StreamSnapshot>();
        foreach (var space in topics.GroupBy(topic => topic.Target.NamespaceId))
        {
            var groups = new List<(FeedTopic Topic, Dictionary<ConfigKey, long> Revisions)>();
            foreach (var scope in space.GroupBy(topic => topic.Target.Group))
            {
                var revisions = await db.RevisionsByPrefix(space.Key, scope.Key, CommonPrefix(scope));
                groups.AddRange(scope.Select(topic => (topic, revisions)));
            }
            var canaries = (await db.Releases.Canaries(space.Key)).ToLookup(canary => canary.Key);
            foreach (var (topic, revisions) in groups)
                states[topic.Target] = Combine(revisions.Where(item => topic.Pattern!.Matches(item.Key.Name))
                    .Select(item => KeyValuePair.Create(item.Key.Name,
                        new StreamSnapshot([], item.Value, CanarySet.Of(canaries[item.Key])))), partial: false);
        }
        return states;
    }

    /// <summary>
    /// 数据库中断期间不能发布，已经交付的配置保持不变。新订阅使用副本中的修订号，副本中没有的配置不出现在结果中，
    /// 不能当作已删除。
    /// </summary>
    internal static Dictionary<StreamTarget, StreamSnapshot> HeldConfigs(OutageMirror? mirror, IEnumerable<FeedTopic> topics)
    {
        var states = new Dictionary<StreamTarget, StreamSnapshot>();
        foreach (var topic in topics)
        {
            var target = topic.Target;
            var held = topic.Latest ?? (topic.Pattern is not { } pattern
                ? mirror?.Snapshot(new(target.NamespaceId, target.Group, target.Name))
                : mirror?.Snapshots(target.NamespaceId, target.Group, pattern) is { } members ? Combine(members, partial: false) : null);
            if (held is not null) states[target] = held;
        }
        return states;
    }

    private static StreamSnapshot Combine(IEnumerable<KeyValuePair<string, StreamSnapshot>> items, bool partial)
    {
        var members = new SortedList<string, StreamSnapshot>(items.ToDictionary(), StringComparer.Ordinal);
        return new StreamSnapshot([]) { Members = members, IsPartial = partial }
            .CheckAt(members.Values.Select(member => member.DueAt).DefaultIfEmpty(long.MaxValue).Min());
    }

    private static string CommonPrefix(IEnumerable<FeedTopic> topics) => topics.Select(topic => topic.Pattern!.Prefix)
        .Aggregate((a, b) => a[..a.AsSpan().CommonPrefixLength(b)]);
}
