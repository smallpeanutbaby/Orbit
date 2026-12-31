using System.Collections.Concurrent;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Application.Streaming;

/// <summary>同一目标的观察者共享原始状态。筛选条件相同的服务订阅者还共用筛选结果，灰度判断仍需分别执行。</summary>
public sealed record StreamSnapshot(IReadOnlyList<Instance> Hosts, long Revision = 0, Canary? Canary = null,
    ServiceSettings? Settings = null)
{
    private ConcurrentDictionary<string, Lazy<ServiceView>>? _views;

    /// <summary>与 Hosts 对应的实例和状态标记。标记的计算较慢，首次访问后保留结果。</summary>
    internal IReadOnlyList<ServiceItem> Items =>
        field ??= [.. Hosts.Select(host => new ServiceItem(host, host.StateTag))];

    /// <summary>返回符合筛选条件的实例，每组条件只筛选一次。</summary>
    public ServiceView View(InstanceFilter filter) =>
        LazyInitializer.EnsureInitialized(ref _views)
            .GetOrAdd(filter.Key, _ => new(() => new(filter.Select(Items, item => item.Host, Settings)))).Value;

    /// <summary>只对命中当前基线的客户端推送灰度修订号。没有发布或已删除时返回零。</summary>
    public long ForReader(ConfigReader reader) =>
        Canary is not null && Canary.Matches(reader, Revision) ? Canary.Revision : Revision;
}
