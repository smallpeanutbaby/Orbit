using Orbit.Application.Streaming;
using Orbit.Domain.Streaming;
using Orbit.Http.Naming;

namespace Orbit.Http.Streaming;

/// <summary>生成一个服务的推送内容。同一服务的帧由按名称和按模式订阅的客户端共用。</summary>
/// <param name="filter">订阅者的筛选条件。</param>
/// <param name="incremental">客户端能够处理增量。</param>
internal sealed class ServiceFrames(InstanceFilter filter, bool incremental)
{
    internal InstanceFilter Filter => filter;

    internal bool Incremental => incremental;

    /// <summary>返回从上一份列表更新到当前列表需要的帧，没有变化时为空。首次推送完整列表。</summary>
    internal byte[]? Next(string service, ServiceView current, ServiceView? previous)
    {
        var changes = previous is null ? null : current.ChangesSince(previous);
        // 纯续约只改变 lastBeat，避免对所有消费端反复广播相同的路由表。
        if (changes is { IsEmpty: true }) return null;
        return incremental && changes is { IsMinor: true }
            ? EventFrame.Share(changes, "service-changes", delta => new
            {
                service,
                updated = delta.Updated.Select(View),
                removed = delta.Removed.Select(address => new { zone = address.ClusterName, address.Ip, address.Port }),
                delta.Total, delta.Protected
            })
            : EventFrame.Share(current, StreamTarget.ServiceKind,
                view => new { service, items = view.Items.Select(View), view.Protected });
    }

    private static InstanceView View(ServiceItem item) => InstanceView.From(item.Host, item.StateTag);
}
