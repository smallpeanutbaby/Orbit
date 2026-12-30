using Orbit.Domain.Naming;

namespace Orbit.Http.Naming;

/// <summary>管理快照与发现接口共用的实例表示。数据库列名、存储模型的属性名不参与协议约定。</summary>
internal sealed record InstanceView(
    string NamespaceId,
    string Group,
    string Service,
    string Zone,
    string Ip,
    int Port,
    double Weight,
    bool Enabled,
    bool Healthy,
    bool Ephemeral,
    Dictionary<string, string> Metadata,
    long LastBeat,
    string StateTag)
{
    internal static InstanceView From(Instance h) => From(h, h.StateTag);

    /// <summary>已有状态标记时直接使用，省去重复计算。</summary>
    internal static InstanceView From(Instance h, string stateTag) => new(h.NamespaceId, h.GroupName, h.ServiceName,
        h.ClusterName, h.Ip, h.Port, h.Weight, h.Enabled, h.Healthy, h.Ephemeral, h.Metadata, h.LastBeat, stateTag);
}
