namespace Orbit.Application.Outage;

/// <summary>节点之间直接发送的消息。数据库正常时只用来检查节点之间能否连通。</summary>
/// <param name="ClusterId">所属的服务端集群。</param>
/// <param name="From">发送消息的节点。</param>
/// <param name="To">接收消息的节点。</param>
/// <param name="Sequence">发送方本次启动以来的编号，逐条增加，重复的消息会被拒绝。</param>
/// <param name="Down">发送方无法访问数据库，需要接收方确认自己能否访问。</param>
/// <param name="Leaving">发送方即将停止。</param>
/// <param name="More">还有变更没有放进这条消息，会接着发送。</param>
/// <param name="Changes">接收方还没有确认的变更。</param>
/// <param name="Beats">上次成功发送之后收到的心跳。</param>
public sealed record PeerMessage(string ClusterId, string From, string To, long Sequence, bool Down, bool Leaving, bool More,
    RegistryChange[] Changes, RegistryBeat[] Beats);
