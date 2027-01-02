using Orbit.Domain.Naming;

namespace Orbit.Application.Dns;

/// <summary>
/// 名称与服务的对照。完整写法为 服务.分组.命名空间，默认分组和第一个命名空间可以省略。
/// 服务名可以带点，所以先列出全部名称再比较，不按点拆分。名称不区分大小写。
/// </summary>
internal sealed class DnsNames
{
    private const string DefaultGroup = "DEFAULT_GROUP";

    private readonly Dictionary<string, ServiceKey> _services = new(StringComparer.OrdinalIgnoreCase);

    // 名称的上级，例如 orders.shop 的 shop。它们没有记录，但不能答复为不存在，否则部分解析器不再查询下级。
    private readonly HashSet<string> _parents = new(StringComparer.OrdinalIgnoreCase);

    internal DnsNames(IReadOnlyList<string> namespaces, IEnumerable<ServiceKey> services)
    {
        ServiceKey[] sorted = [.. services.OrderBy(key => key.GroupName != DefaultGroup)
            .ThenBy(key => key.ServiceName, StringComparer.Ordinal).ThenBy(key => key.GroupName, StringComparer.Ordinal)];
        foreach (var key in sorted.Where(key => key.GroupName == DefaultGroup)) Add(namespaces, key, key.ServiceName);
        foreach (var key in sorted) Add(namespaces, key, key.ServiceName + "." + key.GroupName);
        foreach (var ns in namespaces) _parents.Add(ns);
    }

    /// <summary>查找名称对应的服务。</summary>
    internal ServiceKey? Find(string name) => _services.TryGetValue(name, out var key) ? key : null;

    /// <summary>名称本身没有服务，但存在以它结尾的服务。</summary>
    internal bool IsParent(string name) => _parents.Contains(name);

    /// <summary>是否仍有这个服务。</summary>
    internal bool Contains(ServiceKey key) => Find($"{key.ServiceName}.{key.GroupName}.{key.NamespaceId}") is not null;

    private void Add(IReadOnlyList<string> namespaces, ServiceKey key, string name)
    {
        Add(key, name + "." + key.NamespaceId);
        // 以命名空间结尾的名称只表示该命名空间的服务，不能被其他命名空间中同名的分组占用。
        if (key.NamespaceId == namespaces[0] && !namespaces.Any(ns => name.EndsWith("." + ns, StringComparison.OrdinalIgnoreCase)))
            Add(key, name);
    }

    private void Add(ServiceKey key, string name)
    {
        if (!_services.TryAdd(name, key)) return;
        for (var dot = name.IndexOf('.'); dot >= 0; dot = name.IndexOf('.', dot + 1)) _parents.Add(name[(dot + 1)..]);
    }
}
