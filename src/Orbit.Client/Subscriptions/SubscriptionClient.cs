using Orbit.Client.Applications;
using Orbit.Client.Http;

namespace Orbit.Client.Subscriptions;

/// <summary>管理员查看整个目标集群内的活动 SSE 订阅和批量配置监听。</summary>
public sealed class SubscriptionClient
{
    private readonly OrbitTransport _transport;

    internal SubscriptionClient(OrbitTransport transport) => _transport = transport;

    /// <summary>按空间查询目录。kind 可选 service 或 config，省略筛选条件表示不限，按名称查询时也包含匹配该名称的模式订阅。</summary>
    public Task<SubscriptionPage> ListAsync(string namespaceId = "public", string? kind = null, string? group = null,
        string? name = null, string? appId = null, int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namespaceId);
        if (kind is not (null or "service" or "config")) throw new ArgumentOutOfRangeException(nameof(kind));
        if (group is not null) ArgumentException.ThrowIfNullOrWhiteSpace(group);
        if (name is not null) ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (appId is not null) ApplicationClient.ValidateCode(appId);
        if (page is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(page));
        if (pageSize is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(pageSize));
        return _transport.GetAsync<SubscriptionPage>(ApiRoute.Query(ApiRoute.Subscriptions, ("namespaceId", namespaceId),
            ("kind", kind), ("group", group), ("name", name), ("appId", appId), ("page", page), ("pageSize", pageSize)), ct);
    }
}
