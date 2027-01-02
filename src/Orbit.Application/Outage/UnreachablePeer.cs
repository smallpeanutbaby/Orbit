namespace Orbit.Application.Outage;

/// <summary>在线但联系不上的节点。</summary>
/// <param name="NodeId">节点标识。</param>
/// <param name="Address">访问节点使用的地址。</param>
/// <param name="Reason">最近一次失败的原因。</param>
public sealed record UnreachablePeer(string NodeId, string Address, string Reason);
