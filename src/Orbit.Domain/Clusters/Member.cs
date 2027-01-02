namespace Orbit.Domain.Clusters;

/// <summary>服务端节点的一次启动会话。SessionId 用于区分同名节点前后两次运行。</summary>
/// <param name="ClusterId">所属的服务端集群。</param>
/// <param name="NodeId">节点标识，同一集群内唯一。</param>
/// <param name="Address">展示给管理员的地址。</param>
/// <param name="Version">程序版本。</param>
/// <param name="LastSeen">最近一次续约的数据库时间，为 0 表示已主动离开。</param>
/// <param name="TimeoutMs">超过此时长没有续约视为离线。</param>
/// <param name="SessionId">本次启动的标识。</param>
/// <param name="Streams">节点上的 SSE 连接数。为空表示节点的版本还不能迁移连接。</param>
/// <param name="DrainSession">管理员要求迁出连接的那次启动。节点重启后标识改变，自动恢复接收。</param>
/// <param name="MoveCount">为平衡负载要求节点迁出的连接数，节点取走后清空。</param>
/// <param name="PeerAddress">其他节点访问它使用的地址。为空表示节点的版本过旧，或者没有开启内存登记。</param>
/// <param name="SettingsRevision">节点已经生效的运行设置修订号。为空表示节点的版本还不支持。</param>
public sealed record Member(
    string ClusterId,
    string NodeId,
    string Address,
    string Version,
    long LastSeen,
    long TimeoutMs,
    string SessionId,
    long? Streams = null,
    string? DrainSession = null,
    long? MoveCount = null,
    string? PeerAddress = null,
    long? SettingsRevision = null)
{
    /// <summary>管理员已要求本次启动的节点迁出全部连接。</summary>
    public bool Draining => DrainSession == SessionId;

    /// <summary>LastSeen 为 0 表示主动离开，其他情况按数据库时间和该节点自己的超时判定。</summary>
    public bool Alive(long now) => LastSeen > 0 && now - LastSeen < TimeoutMs;
}
