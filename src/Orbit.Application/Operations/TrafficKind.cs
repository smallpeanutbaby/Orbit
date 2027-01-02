namespace Orbit.Application.Operations;

/// <summary>触发流量上限的类别，同时用作指标标签。</summary>
public enum TrafficKind
{
    /// <summary>读取配置和查询实例。</summary>
    Reads,

    /// <summary>注册和修改实例。</summary>
    Registrations,

    /// <summary>其他请求。</summary>
    Management,

    /// <summary>推送连接和长轮询。</summary>
    Connections,

    /// <summary>同一来源 IP 的请求。</summary>
    IpRequests,

    /// <summary>同一来源 IP 的推送连接和长轮询。</summary>
    IpConnections
}
