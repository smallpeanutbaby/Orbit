using Orbit.Domain.Naming;

namespace Orbit.Http.Naming;

/// <summary>一个实例地址的运维设置。没有覆盖的字段为空，从未注册过的地址的 own 为空。</summary>
internal sealed record OverrideView(
    string NamespaceId,
    string Group,
    string Service,
    string Zone,
    string Ip,
    int Port,
    double? Weight,
    bool? Enabled,
    Dictionary<string, string>? Metadata,
    OwnSettings? Own,
    string Actor,
    long UpdatedAt)
{
    internal static OverrideView From(InstanceOverride item) => new(item.Key.Service.NamespaceId, item.Key.Service.GroupName,
        item.Key.Service.ServiceName, item.Key.ClusterName, item.Key.Ip, item.Key.Port,
        item.Weight, item.Enabled, item.Metadata, item.Own, item.Actor, item.UpdatedAt);
}
