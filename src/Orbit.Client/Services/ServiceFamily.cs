using System.Collections.Immutable;
using Orbit.Client.Http;

namespace Orbit.Client.Services;

/// <summary>一条按模式订阅的连接上全部匹配的服务。每个服务各自应用全量和增量，名称列表决定哪些服务仍然存在。</summary>
internal sealed class ServiceFamily(string namespaceId, string group)
{
    private static readonly ImmutableSortedDictionary<string, IReadOnlyList<ServiceInstance>> Empty =
        ImmutableSortedDictionary.Create<string, IReadOnlyList<ServiceInstance>>(StringComparer.Ordinal);

    private readonly Dictionary<string, ServiceList> _lists = [];
    private ImmutableSortedDictionary<string, IReadOnlyList<ServiceInstance>> _services = Empty;
    private bool _complete;

    /// <summary>连接断开后丢弃全部内容，新连接会重新推送。</summary>
    internal void Reset()
    {
        _lists.Clear();
        (_services, _complete) = (Empty, false);
    }

    /// <summary>处理一个事件，返回更新后的全部服务。首次名称列表到达之前还不完整，或内容没有变化时，状态中没有服务。不认识的事件类型返回 null。</summary>
    internal State? Apply(string kind, byte[] data)
    {
        switch (kind)
        {
            case ServiceList.FullKind:
                var full = JsonProtocol.Decode<ServiceList.FullList>(data);
                var name = Required(full.Service);
                if (!_lists.TryGetValue(name, out var list)) _lists[name] = list = new();
                Store(name, full.Items, list.Replace(full.Items));
                break;
            case ServiceList.ChangesKind:
                var changes = JsonProtocol.Decode<ServiceList.ServiceChanges>(data);
                Store(Required(changes.Service), changes.Updated, _lists.GetValueOrDefault(changes.Service!, new()).Update(changes));
                break;
            case "services":
                var names = JsonProtocol.Decode<NameList>(data).Names.ToHashSet(StringComparer.Ordinal);
                if (names.Any(item => !_lists.ContainsKey(item))) throw new InvalidDataException("服务推送缺少名称列表中的服务。");
                string[] gone = [.. _lists.Keys.Except(names)];
                // 新增的服务已经随它的实例通知过，不再重复。
                if (_complete && gone.Length == 0) return new(null);
                foreach (var item in gone) _lists.Remove(item);
                _services = _services.RemoveRange(gone);
                _complete = true;
                break;
            default: return null;
        }
        return new(_complete ? _services : null);
    }

    private void Store(string name, ServiceInstance[] received, IReadOnlyList<ServiceInstance> items)
    {
        if (received.Any(item => item.Service != name || item.NamespaceId != namespaceId || item.Group != group))
            throw new InvalidDataException("服务推送中的目标不匹配。");
        _services = _services.SetItem(name, items);
    }

    private static string Required(string? name) => name ?? throw new InvalidDataException("服务推送缺少服务名。");

    /// <summary>应用一个事件之后的状态。首次推送尚未完成或没有变化时 Services 为空。</summary>
    internal sealed record State(IReadOnlyDictionary<string, IReadOnlyList<ServiceInstance>>? Services);

    private sealed record NameList(string[] Names);
}
