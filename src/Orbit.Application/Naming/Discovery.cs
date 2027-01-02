using Orbit.Application.Streaming;

namespace Orbit.Application.Naming;

/// <summary>一次查询得到的实例。</summary>
/// <param name="Items">符合筛选条件的实例和状态标记。</param>
/// <param name="Protected">健康实例过少，保护阈值已生效。此时只查可用实例的请求也会得到不健康的实例。</param>
public sealed record Discovery(IReadOnlyList<ServiceItem> Items, bool Protected);
