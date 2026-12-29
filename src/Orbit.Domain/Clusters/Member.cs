namespace Orbit.Domain.Clusters;

/// <summary>服务端节点的一次启动会话。SessionId 用于区分同名节点前后两次运行。</summary>
public sealed record Member(
    string ClusterId,
    string NodeId,
    string Address,
    string Version,
    long LastSeen,
    long TimeoutMs,
    string SessionId)
{
    /// <summary>LastSeen 为 0 表示主动离开，其他情况按数据库时间和该节点自己的超时判定。</summary>
    public bool Alive(long now) => LastSeen > 0 && now - LastSeen < TimeoutMs;
}
