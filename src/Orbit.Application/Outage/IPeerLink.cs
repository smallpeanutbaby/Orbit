using Orbit.Domain.Clusters;

namespace Orbit.Application.Outage;

/// <summary>向同一集群的其他节点发送消息。双方用各自的启动标识核对身份。</summary>
public interface IPeerLink
{
    /// <summary>发送消息并等待回复。无法连接、超时或身份不符时抛出异常。</summary>
    /// <param name="self">本节点的成员记录。</param>
    /// <param name="peer">接收消息的节点。</param>
    /// <param name="message">消息内容。</param>
    /// <param name="ct">停止等待。</param>
    Task<PeerReply> Send(Member self, Member peer, PeerMessage message, CancellationToken ct);
}
