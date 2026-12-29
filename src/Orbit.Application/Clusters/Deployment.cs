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
    int NodeTimeoutMs);
