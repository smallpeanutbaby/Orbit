using Orbit.Client.Http;

namespace Orbit.Client.Services;

/// <summary>管理服务实例与心跳。客户端不会自动启动续约线程，也不代替应用选择业务实例。</summary>
public sealed class ServiceClient
{
    private readonly OrbitTransport _transport;
    internal ServiceClient(OrbitTransport transport) => _transport = transport;

    /// <summary>仅创建新实例，重复注册返回 409。未指定持久性时使用临时租约。</summary>
    public Task<ServiceInstance> RegisterAsync(InstanceKey key, InstanceSettings? settings = null,
        CancellationToken ct = default) => WriteAsync(HttpMethod.Post, key, settings ?? new(), null, ct);

    /// <summary>只更新明确提供的属性。传入读取时的状态标记可以检测并发编辑。</summary>
    public Task<ServiceInstance> UpdateAsync(InstanceKey key, InstanceSettings settings,
        string? expectedState = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return WriteAsync(HttpMethod.Patch, key, settings, expectedState, ct);
    }

    private Task<ServiceInstance> WriteAsync(HttpMethod method, InstanceKey key, InstanceSettings settings,
        string? expectedState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        // 创建和更新使用相同的顶层字段。空属性会被序列化器省略，false 和零权重会保留。
        var payload = new
        {
            key.NamespaceId, key.Group, key.Service, key.Zone, key.Ip, key.Port,
            settings.Weight, settings.Enabled, settings.Healthy, settings.Ephemeral, settings.Metadata, expectedState
        };
        return _transport.SendAsync<ServiceInstance>(method, ApiRoute.Instances, payload, ct);
    }

    /// <summary>查询一个指定地址的实例。缺失或已过期时返回 404。</summary>
    public Task<ServiceInstance> GetAsync(InstanceKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _transport.GetAsync<ServiceInstance>(key.Query(), ct);
    }

    /// <summary>按完整实例键注销。传入原状态标记可避免注销已被其他操作者修改的实例。</summary>
    public Task UnregisterAsync(InstanceKey key, string? expectedState = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _transport.DeleteAsync(key.Query(expectedState), ct);
    }

    /// <summary>发送一次心跳。404 表示租约已不存在，调用方应按业务状态决定是否重新注册。</summary>
    /// <returns>下一次心跳的建议间隔，单位为毫秒。</returns>
    public async Task<int> HeartbeatAsync(InstanceKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        var result = await _transport.SendAsync<HeartbeatReply>(HttpMethod.Post, ApiRoute.Heartbeat, key, ct)
            .ConfigureAwait(false);
        if (result.IntervalMs <= 0) throw new InvalidDataException("服务端返回的心跳间隔必须为正数。");
        return result.IntervalMs;
    }

    /// <summary>读取服务实例列表。默认只包含健康、启用且权重大于零的实例。</summary>
    /// <param name="service">服务名。</param>
    /// <param name="namespaceId">命名空间。</param>
    /// <param name="group">服务分组。</param>
    /// <param name="zones">允许的可用区，省略时查询全部可用区。</param>
    /// <param name="availableOnly">设为 false 时也返回暂停、零权重和不健康的未过期实例。</param>
    /// <param name="ct">整个查询及故障切换共享的取消令牌。</param>
    public async Task<IReadOnlyList<ServiceInstance>> DiscoverAsync(string service, string namespaceId = "public",
        string group = "DEFAULT_GROUP", IEnumerable<string>? zones = null, bool availableOnly = true,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        var path = ApiRoute.Query(ApiRoute.Services + "/instances", ("namespaceId", namespaceId), ("group", group),
            ("service", service), ("zones", zones is null ? null : string.Join(",", zones)),
            ("availableOnly", availableOnly));
        var result = await _transport.GetAsync<ItemList<ServiceInstance>>(path, ct).ConfigureAwait(false);
        return result.Items;
    }

    /// <summary>分页查询命名空间与分组内的服务名，页码从 1 开始。</summary>
    public Task<ServicePage> ListAsync(string namespaceId = "public", string group = "DEFAULT_GROUP",
        int page = 1, int pageSize = 20, CancellationToken ct = default) =>
        _transport.GetAsync<ServicePage>(ApiRoute.Query(ApiRoute.Services, ("namespaceId", namespaceId),
            ("group", group), ("page", page), ("pageSize", pageSize)), ct);
}
