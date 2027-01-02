using System.Net;
using System.Runtime.CompilerServices;
using Orbit.Client.Snapshots;

namespace Orbit.Client.Services;

/// <summary>固定发现范围，供网关和普通调用方将 Orbit 实例解析为可连接的 IP 端点。</summary>
/// <remarks>不推断协议、路由路径或负载均衡策略。业务元数据不能改变目标主机或端口。</remarks>
public sealed class OrbitServiceTarget
{
    private readonly HashSet<string> _zones;

    /// <summary>服务名，按原始大小写匹配。</summary>
    public string Service { get; }

    /// <summary>服务所在的命名空间。</summary>
    public string NamespaceId { get; }

    /// <summary>服务分组。</summary>
    public string Group { get; }

    /// <summary>允许的可用区，空列表表示全部。构造时复制，后续修改输入列表不影响订阅。</summary>
    public IReadOnlyList<string> Zones { get; }

    /// <summary>绑定一个服务。可用区名称不能含逗号，因为发现接口使用逗号分隔多个区域。</summary>
    public OrbitServiceTarget(string service, string namespaceId = "public", string group = "DEFAULT_GROUP",
        IEnumerable<string>? zones = null)
    {
        Service = Validate(service, nameof(service));
        if (Service.Contains("@@")) throw new ArgumentException("服务名与分组必须分别指定。", nameof(service));
        NamespaceId = Validate(namespaceId, nameof(namespaceId));
        Group = Validate(group, nameof(group));
        _zones = new(StringComparer.Ordinal);
        foreach (var zone in zones ?? [])
        {
            var name = Validate(zone, nameof(zones));
            if (name.Contains(',')) throw new ArgumentException("每项只能指定一个可用区。", nameof(zones));
            _zones.Add(name);
        }
        Zones = Array.AsReadOnly(_zones.Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>从注册中心读取当前可用端点。查询失败时将异常交给调用方。</summary>
    public async Task<IReadOnlyList<IPEndPoint>> ResolveAsync(OrbitClient client, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        return Addresses(Endpoints(await client.Services.DiscoverAsync(Service, NamespaceId, Group,
            Zones.Count == 0 ? null : Zones, availableOnly: true, ct: ct).ConfigureAwait(false)));
    }

    /// <summary>通过 SSE 接收完整端点列表。断线时返回空列表，重连后交付新快照。权限失效时抛出异常。</summary>
    public async IAsyncEnumerable<IReadOnlyList<IPEndPoint>> WatchAsync(OrbitClient client,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var update in StreamAsync(client, ct).ConfigureAwait(false)) yield return Addresses(update.Value);
    }

    /// <summary>通过 SSE 接收带权重的完整端点列表。断线时返回 IsStale 为 true 的空列表，可与“没有可用实例”区分。</summary>
    public async IAsyncEnumerable<ReadResult<IReadOnlyList<ServiceEndpoint>>> StreamAsync(OrbitClient client,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var stream = client.Services.StreamAsync(Service, NamespaceId, Group,
            Zones.Count == 0 ? null : Zones, availableOnly: true, ct: ct);
        await foreach (var update in stream.ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            yield return new(update.IsStale ? [] : Endpoints(update.Value), update.CapturedAt, update.IsStale)
                { IsProtected = update.IsProtected, IsLocal = update.IsLocal };
        }
    }

    /// <summary>持续跟踪可用实例，直到取消。用于需要在注册中心故障期间继续转发流量的网关和客户端。</summary>
    /// <remarks>断线、限流或响应无效时不调用 <paramref name="publish"/>，调用方沿用上一份列表。读取权限被撤销时发布空列表。
    /// 从未取得列表时，启用了离线快照的客户端会先发布有效期内的本地副本。客户端开启推空保护时，列表变空也沿用上一份。回调依次执行，不应抛出异常。</remarks>
    /// <param name="client">由调用方管理的客户端。</param>
    /// <param name="publish">收到完整列表时调用，用新列表替换旧列表。</param>
    /// <param name="report">订阅中断时报告原因，之后会自动重试。异常可能包含响应详情，不要直接写入日志。</param>
    /// <param name="reconnectGrace">重连后保留尚未重新注册的原有实例的时长，默认 30 秒。</param>
    /// <param name="ct">停止跟踪。</param>
    public Task TrackAsync(OrbitClient client, Action<IReadOnlyList<ServiceEndpoint>> publish,
        Action<Exception>? report = null, TimeSpan? reconnectGrace = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(publish);
        // 数据库主备切换后，实例可能要二十多秒才能重新注册。期间已经下线的实例由调用方换实例避开。
        var grace = reconnectGrace ?? TimeSpan.FromSeconds(30);
        if (grace < TimeSpan.Zero || grace > TimeSpan.FromHours(1)) throw new ArgumentOutOfRangeException(nameof(reconnectGrace));
        return new ServiceTracker(this, client, publish, report, grace).RunAsync(ct);
    }

    // 注册中心不可用时返回有效期内的本地快照。
    internal async Task<IReadOnlyList<ServiceEndpoint>> ReadAsync(OrbitClient client, CancellationToken ct) =>
        Endpoints((await client.Services.ReadAsync(Service, NamespaceId, Group,
            Zones.Count == 0 ? null : Zones, availableOnly: true, ct: ct).ConfigureAwait(false)).Value);

    private static string Validate(string value, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        if (value.Length > 200 || value != value.Trim() || value.Any(char.IsControl))
            throw new ArgumentException("名称不能有首尾空白或控制字符，最多 200 个字符。", parameter);
        return value;
    }

    private static IPEndPoint[] Addresses(IReadOnlyList<ServiceEndpoint> endpoints) =>
        endpoints.Select(endpoint => endpoint.Address).ToArray();

    private IReadOnlyList<ServiceEndpoint> Endpoints(IReadOnlyList<ServiceInstance> rows)
    {
        // 相同 IP 和端口跨可用区出现时只加入一次，避免重复记录影响网关负载分配。
        // 权重不同时取较小值，运维在任一可用区降权都能生效。
        var endpoints = new Dictionary<IPEndPoint, double>();
        foreach (var row in rows)
        {
            if (row.NamespaceId != NamespaceId || row.Group != Group || row.Service != Service)
                throw new InvalidDataException("注册中心返回了其他服务范围的实例。");
            if (_zones.Count > 0 && !_zones.Contains(row.Zone)) continue;
            if (!row.Enabled || !double.IsFinite(row.Weight) || row.Weight <= 0) continue;
            if (row.Port is < 1 or > 65535 || !IPAddress.TryParse(row.Ip, out var ip) ||
                (!row.Ip.Contains(':') && row.Ip != ip.ToString()))
                throw new InvalidDataException("注册中心返回的实例地址无效。");
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            var address = new IPEndPoint(ip, row.Port);
            endpoints[address] = endpoints.TryGetValue(address, out var weight) ? Math.Min(weight, row.Weight) : row.Weight;
        }
        // 排序稳定，纯心跳或数据源重排不会触发无意义的网关配置变更。
        return endpoints.OrderBy(item => item.Key.ToString(), StringComparer.Ordinal)
            .Select(item => new ServiceEndpoint(item.Key, item.Value)).ToArray();
    }
}
