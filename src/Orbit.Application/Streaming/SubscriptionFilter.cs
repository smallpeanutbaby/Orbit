namespace Orbit.Application.Streaming;

/// <summary>限制在一个集群的一个空间内查询，省略的条件不参与筛选。</summary>
public sealed record SubscriptionFilter(string NamespaceId, string? Kind, string? Group, string? Name,
    string? AppId, int Page, int PageSize);
