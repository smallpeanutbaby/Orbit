using Orbit.Domain.Naming;

namespace Orbit.Application.Streaming;

/// <summary>查询和订阅服务时的筛选条件，两者共用同一套规则。条件相同的订阅者共用同一份列表。</summary>
public sealed class InstanceFilter
{
    private readonly HashSet<string> _zones;
    private readonly bool _availableOnly;

    /// <summary>可用区为空时不限制区域，顺序和重复项不影响结果。</summary>
    public InstanceFilter(IEnumerable<string> zones, bool availableOnly)
    {
        _zones = zones.ToHashSet(StringComparer.Ordinal);
        _availableOnly = availableOnly;
        // 查询参数用逗号分隔可用区，名称本身不会含有逗号。
        Key = availableOnly + "," + string.Join(',', _zones.Order(StringComparer.Ordinal));
    }

    /// <summary>标识一组筛选条件，相同条件得到相同的值。</summary>
    internal string Key { get; }

    /// <summary>
    /// 按可用区和可用状态筛选。占比在筛选出的可用区内计算，保护生效时保留不健康的实例，
    /// 主动停用和权重为零的实例始终不返回。
    /// </summary>
    internal (T[] Items, bool Protected) Select<T>(IEnumerable<T> items, Func<T, Instance> host, ServiceSettings? settings)
    {
        T[] local = [.. items.Where(item => _zones.Count == 0 || _zones.Contains(host(item).ClusterName))];
        T[] serving = [.. local.Where(item => host(item).IsServing)];
        T[] healthy = [.. serving.Where(item => host(item).Healthy)];
        var guarded = settings?.Protects(healthy.Length, serving.Length) == true;
        return (!_availableOnly ? local : guarded ? serving : healthy, guarded);
    }
}
