using Orbit.Domain.Naming;

namespace Orbit.Application.Streaming;

/// <summary>推送列表中的一个实例，以及预先算好的状态标记。</summary>
public sealed record ServiceItem(Instance Host, string StateTag)
{
    /// <summary>订阅者能看到的内容是否相同。普通心跳只更新续约时间，不算变化。</summary>
    internal bool Matches(ServiceItem other) => StateTag == other.StateTag && Host.Healthy == other.Host.Healthy;
}
