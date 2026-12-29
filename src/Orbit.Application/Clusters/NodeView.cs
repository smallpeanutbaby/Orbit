namespace Orbit.Application.Clusters;

/// <summary>对控制台公开的节点状态，不包含用于续约的内部会话标识。</summary>
public sealed record NodeView(
    string ClusterId,
    string NodeId,
    string Address,
    string Version,
    long LastSeen,
    bool Online);
