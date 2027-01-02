using Orbit.Application.Naming;
using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>数据库中断期间一个实例的最新变更，由各节点互相同步，恢复后写入数据库。</summary>
/// <param name="Key">实例地址。</param>
/// <param name="Own">应用自己提交的设置，不含运维设置。为空表示实例已经移除。</param>
/// <param name="Healthy">应用上报的健康状态。</param>
/// <param name="BeatAt">最近一次心跳的时间。</param>
/// <param name="Action">恢复后写入审计的动作。</param>
/// <param name="Actor">操作者。</param>
/// <param name="Time">变更时间，用数据库时间推算。同一实例以较晚的变更为准。</param>
/// <param name="NodeId">受理变更的节点，时间相同时用来确定先后。</param>
public sealed record RegistryChange(InstanceKey Key, OwnSettings? Own, bool Healthy, long BeatAt, string Action, string Actor,
    long Time, string NodeId)
{
    /// <summary>是否应当用本次变更替换已知的变更。</summary>
    internal bool Replaces(RegistryChange? known) => known is null || Time > known.Time ||
        Time == known.Time && string.CompareOrdinal(NodeId, known.NodeId) > 0;

    /// <summary>审计中使用的目标名称。</summary>
    internal string Target => Registry.Target(Key);

    /// <summary>应用提交的实例，不含运维设置。</summary>
    internal Instance Instance(OwnSettings own, long beatAt) => new(Key.Service.NamespaceId, Key.Service.GroupName, Key.Service.ServiceName,
        Key.ClusterName, Key.Ip, Key.Port, own.Weight, own.Enabled, Healthy, true, own.Metadata, beatAt);
}
