namespace Orbit.Client.Services;

/// <summary>推空保护。一个服务的全部实例同时消失时，多半是注册中心或网络的问题，继续使用最后一份列表。</summary>
internal sealed class EmptyGuard(bool enabled)
{
    private IReadOnlyList<ServiceInstance> _last = [];

    /// <summary>列表变空时返回应继续使用的列表，不需要保护时返回空引用并记住当前列表。</summary>
    internal IReadOnlyList<ServiceInstance>? Hold(IReadOnlyList<ServiceInstance> current)
    {
        if (enabled && current.Count == 0 && _last.Count > 0) return _last;
        _last = current;
        return null;
    }

    private IReadOnlyDictionary<string, IReadOnlyList<ServiceInstance>> _services = new Dictionary<string, IReadOnlyList<ServiceInstance>>();

    /// <summary>按模式订阅时逐个服务保护，返回应使用的全部列表，以及其中是否有保留的旧列表。</summary>
    internal (IReadOnlyDictionary<string, IReadOnlyList<ServiceInstance>> Services, bool Kept) Hold(
        IReadOnlyDictionary<string, IReadOnlyList<ServiceInstance>> current)
    {
        if (!enabled) return (current, false);
        var emptied = _services.Where(item => item.Value.Count > 0 && current.GetValueOrDefault(item.Key) is not { Count: > 0 }).ToArray();
        if (emptied.Length > 0)
        {
            var merged = new Dictionary<string, IReadOnlyList<ServiceInstance>>(current, StringComparer.Ordinal);
            foreach (var (name, items) in emptied) merged[name] = items;
            current = merged;
        }
        _services = current;
        return (current, emptied.Length > 0);
    }
}
