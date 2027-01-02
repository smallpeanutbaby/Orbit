using Orbit.Application.Operations;

namespace Orbit.Http;

/// <summary>路由标记，说明请求计入哪一类流量上限。为空表示不受限制。</summary>
internal sealed record TrafficClass(TrafficKind? Kind)
{
    /// <summary>续约、注销和恢复运行所需的操作。限制它们会使实例被误删，或使管理员无法处理故障。</summary>
    internal static readonly TrafficClass Exempt = new((TrafficKind?)null);

    internal static readonly TrafficClass Reads = new(TrafficKind.Reads);
    internal static readonly TrafficClass Registrations = new(TrafficKind.Registrations);
    internal static readonly TrafficClass Management = new(TrafficKind.Management);
    internal static readonly TrafficClass Connections = new(TrafficKind.Connections);
}
