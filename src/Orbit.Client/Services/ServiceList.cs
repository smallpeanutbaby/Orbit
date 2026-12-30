using Orbit.Client.Http;

namespace Orbit.Client.Services;

/// <summary>一条订阅连接上的完整实例列表。首个事件带来全量，之后应用增量，顺序始终与服务端一致。</summary>
internal sealed class ServiceList
{
    private Dictionary<(string Zone, string Ip, int Port), ServiceInstance>? _items;

    /// <summary>连接断开后丢弃列表，新连接会重新推送全量。</summary>
    internal void Reset() => _items = null;

    /// <summary>处理一个事件并返回更新后的完整列表，不认识的事件类型返回 null。</summary>
    internal IReadOnlyList<ServiceInstance>? Apply(string kind, byte[] data)
    {
        if (kind == "service")
        {
            var items = JsonProtocol.Decode<ItemList<ServiceInstance>>(data).Items;
            _items = [];
            foreach (var item in items) _items[(item.Zone, item.Ip, item.Port)] = item;
            return items;
        }
        if (kind != "service-changes") return null;
        if (_items is null) throw new InvalidDataException("服务推送缺少首个完整列表。");
        var changes = JsonProtocol.Decode<ServiceChanges>(data);
        foreach (var address in changes.Removed) _items.Remove((address.Zone, address.Ip, address.Port));
        foreach (var item in changes.Updated) _items[(item.Zone, item.Ip, item.Port)] = item;
        // 数量不符说明漏掉了变更。按断线处理，重连后会收到完整列表。
        if (_items.Count != changes.Total) throw new IOException("服务推送的增量与本地列表不一致。");
        return [.. _items.Values.OrderBy(item => item.Ip, StringComparer.Ordinal).ThenBy(item => item.Port)
            .ThenBy(item => item.Zone, StringComparer.Ordinal)];
    }

    private sealed record ServiceChanges(ServiceInstance[] Updated, Address[] Removed, int Total);

    private sealed record Address(string Zone, string Ip, int Port);
}
