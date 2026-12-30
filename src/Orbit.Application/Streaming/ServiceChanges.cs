using Orbit.Domain.Naming;

namespace Orbit.Application.Streaming;

/// <summary>同一服务的两份列表之间的差异。</summary>
/// <param name="Updated">新增的实例，以及设置或健康状态有变化的实例。</param>
/// <param name="Removed">不再出现在列表中的实例，包括不再满足筛选条件的。</param>
/// <param name="Total">应用全部变化后的实例总数，供订阅者核对有无遗漏。</param>
/// <param name="Protected">保护阈值当前是否生效。</param>
/// <param name="Switched">保护状态与上一份列表不同。</param>
public sealed record ServiceChanges(IReadOnlyList<ServiceItem> Updated, IReadOnlyList<InstanceKey> Removed, int Total,
    bool Protected = false, bool Switched = false)
{
    /// <summary>为真时两份列表对订阅者没有区别，无须推送。</summary>
    public bool IsEmpty => Updated.Count + Removed.Count == 0 && !Switched;

    /// <summary>变化不超过总数的一半。变化更多时完整列表并不比增量大多少，订阅者处理也更简单。</summary>
    public bool IsMinor => (Updated.Count + Removed.Count) * 2 <= Total;
}
