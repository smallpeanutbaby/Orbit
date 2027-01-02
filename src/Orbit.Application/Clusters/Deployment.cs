using Orbit.Domain.Naming;

namespace Orbit.Application.Clusters;

/// <summary>启动时确定的本节点信息。Lease 管理业务实例，NodeHeartbeatMs 和 NodeTimeoutMs 管理服务端节点。</summary>
public sealed record Deployment(
    string ClusterId,
    string NodeId,
    string Address,
    string Version,
    string Provider,
    bool Standalone,
    LeasePolicy Lease,
    int NodeHeartbeatMs,
    int NodeTimeoutMs)
{
    /// <summary>集群内所有节点必须采用相同的发布审批策略。</summary>
    public bool RequireApproval { get; init; }

    /// <summary>其他节点访问本节点使用的地址。数据库中断时不登记实例的节点没有地址。</summary>
    public string? PeerAddress { get; init; }

    /// <summary>所有节点超过此时长没有续约成功，视为集群无法写入。实例的租约在此期间暂停计时。</summary>
    public int OutageAfterMs => NodeHeartbeatMs * 3;
}
