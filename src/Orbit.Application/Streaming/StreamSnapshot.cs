using System.Collections.Concurrent;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Application.Streaming;

/// <summary>同一目标的观察者共享原始状态。筛选条件相同的服务订阅者还共用筛选结果，灰度判断仍需分别执行。</summary>
public sealed record StreamSnapshot(IReadOnlyList<Instance> Hosts, long Revision = 0, CanarySet? Canaries = null,
    ServiceSettings? Settings = null)
{
    private ConcurrentDictionary<string, Lazy<ServiceView>>? _views;

    /// <summary>按模式订阅时，以名称为键的全部匹配项，按名称排序。订阅单个名称时为空。</summary>
    public IReadOnlyDictionary<string, StreamSnapshot>? Members { get; init; }

    /// <summary>健康或过期状态可能随时间变化的最早时刻，使用数据库时间。只由读取循环访问。</summary>
    internal long DueAt { get; private set; } = long.MaxValue;

    /// <summary>只重新读取了部分匹配项，其余沿用上一次的内容。</summary>
    internal bool IsPartial { get; init; }

    /// <summary>设置下次需要检查的时刻并返回自身。</summary>
    internal StreamSnapshot CheckAt(long dueAt)
    {
        DueAt = dueAt;
        return this;
    }

    /// <summary>内容没有变化时沿用之前的对象，订阅者不必再次比较，已经筛选和编码的结果也可以继续使用。</summary>
    internal StreamSnapshot Keep(StreamSnapshot? previous) =>
        previous is not null && Matches(previous) ? previous.CheckAt(DueAt) : this;

    /// <summary>与 Hosts 对应的实例和状态标记。标记的计算较慢，首次访问后保留结果。</summary>
    internal IReadOnlyList<ServiceItem> Items =>
        field ??= [.. Hosts.Select(host => new ServiceItem(host, host.StateTag))];

    /// <summary>订阅者能看到的内容是否相同。普通心跳只更新续约时间，不算变化。</summary>
    internal bool Matches(StreamSnapshot other) => Revision == other.Revision && Equals(Canaries, other.Canaries) &&
        Settings == other.Settings && Items.Count == other.Items.Count &&
        Items.Zip(other.Items).All(pair => pair.First.Matches(pair.Second)) &&
        (Members is null || other.Members is not null && Members.Count == other.Members.Count &&
            Members.All(pair => other.Members.TryGetValue(pair.Key, out var member) && pair.Value.Matches(member)));

    /// <summary>返回符合筛选条件的实例，每组条件只筛选一次。</summary>
    public ServiceView View(InstanceFilter filter) =>
        LazyInitializer.EnsureInitialized(ref _views)
            .GetOrAdd(filter.Key, _ => new(() => new(filter.Select(Items, item => item.Host, Settings)))).Value;

    /// <summary>只对命中当前基线的客户端推送灰度修订号。没有发布或已删除时返回零。</summary>
    public long ForReader(ConfigReader reader) =>
        Canaries?.Match(reader, Revision)?.Revision ?? Revision;
}
