using System.Collections.Concurrent;
using Orbit.Client;
using Orbit.Client.Services;

namespace Orbit.Extensions.Discovery;

/// <summary>同一目标的所有 HttpClient 共用一条订阅。IHttpClientFactory 定期更换处理器时，订阅保持不变。</summary>
internal sealed class SelectorCache(OrbitClient client, OrbitOptions options) : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<ServiceSelector>> _selectors = new(StringComparer.Ordinal);

    internal ServiceSelector Get(string service, string? group, string? namespaceId, IEnumerable<string>? zones)
    {
        var target = new OrbitServiceTarget(service, namespaceId ?? options.NamespaceId, group ?? options.Group, zones);
        // 名称不允许控制字符，可用区不含逗号，拼接结果不会混淆。
        var key = string.Join('\n', target.NamespaceId, target.Group, target.Service, string.Join(',', target.Zones));
        return _selectors.GetOrAdd(key, _ => new(() => new(client, target))).Value;
    }

    public void Dispose()
    {
        foreach (var selector in _selectors.Values.Where(item => item.IsValueCreated)) selector.Value.Dispose();
    }
}
