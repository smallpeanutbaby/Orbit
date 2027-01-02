using Orbit.Domain.Common;

namespace Orbit.Application.Operations;

/// <summary>单个节点的流量上限，为零表示不限。心跳、注销和健康检查始终不受限制。</summary>
public sealed record TrafficLimits
{
    /// <summary>超出上限时的处理。</summary>
    public TrafficMode Mode { get; init; }

    /// <summary>同时保持的推送连接和长轮询总数。</summary>
    public int Connections { get; init; }

    /// <summary>同一来源 IP 同时保持的推送连接和长轮询数量。</summary>
    public int ConnectionsPerIp { get; init; }

    /// <summary>每秒读取单条配置和查询实例的次数。</summary>
    public int ReadsPerSecond { get; init; }

    /// <summary>每秒注册和修改实例的次数。</summary>
    public int RegistrationsPerSecond { get; init; }

    /// <summary>每秒的其他请求数，例如发布配置、列表查询和控制台操作。</summary>
    public int ManagementPerSecond { get; init; }

    /// <summary>同一来源 IP 每秒的请求数，包含以上三类。</summary>
    public int RequestsPerIpPerSecond { get; init; }

    /// <summary>上限不能为负数。返回自身，便于在读取设置时校验。</summary>
    public TrafficLimits Check()
    {
        if (!Enum.IsDefined(Mode) || new[] { Connections, ConnectionsPerIp, ReadsPerSecond, RegistrationsPerSecond,
                ManagementPerSecond, RequestsPerIpPerSecond }.Any(value => value is < 0 or > 1_000_000))
            throw Fault.Invalid("限流方式须为 Off、Observe 或 Enforce，各项上限须为 0 到 1000000。");
        return this;
    }
}
