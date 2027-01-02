namespace Orbit.Application.Clusters;

/// <summary>对控制台公开的节点状态，不包含用于续约的内部会话标识。</summary>
/// <param name="ClusterId">所属的服务端集群。</param>
/// <param name="NodeId">节点标识。</param>
/// <param name="Address">展示地址。</param>
/// <param name="Version">程序版本。</param>
/// <param name="LastSeen">最近一次续约的时间，正常退出后为 0。</param>
/// <param name="Online">租约是否有效。</param>
/// <param name="Streams">最近一次续约时的 SSE 连接数。离线或版本过旧时为空。</param>
/// <param name="Draining">是否正在迁出连接。</param>
public sealed record NodeView(
    string ClusterId,
    string NodeId,
    string Address,
    string Version,
    long LastSeen,
    bool Online,
    long? Streams,
    bool Draining);
