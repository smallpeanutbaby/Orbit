using Orbit.Domain.Configuration;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>限制在一个集群的一个空间内查询，省略的条件不参与筛选。</summary>
public sealed record SubscriptionFilter(string NamespaceId, string? Kind, string? Group, string? Name,
    string? AppId, int Page, int PageSize)
{
    /// <summary>只查询一个配置的监听者时返回它的键，此时汇总各修订号的连接数。</summary>
    public ConfigKey? Single => Kind == StreamTarget.ConfigKind && Group is not null && Name is not null ? new(NamespaceId, Group, Name) : null;
}
