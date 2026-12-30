using Orbit.Domain.Naming;

namespace Orbit.Application.Streaming;

/// <summary>订阅服务时的筛选条件。条件相同的订阅者共用同一份列表。</summary>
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

    internal bool Accepts(Instance host) =>
        (_zones.Count == 0 || _zones.Contains(host.ClusterName)) && (!_availableOnly || host.IsAvailable());
}
