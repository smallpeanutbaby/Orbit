namespace Orbit.Application.Outage;

/// <summary>节点处理完消息后的回复，返回时消息中的变更已经保存。</summary>
/// <param name="From">回复的节点。</param>
/// <param name="Sequence">对应的消息编号。</param>
/// <param name="Up">回复的节点能够访问数据库。</param>
/// <param name="AgeMs">回复的节点最近一次与数据库核对距今的毫秒数。</param>
/// <param name="Contacts">回复的节点能够联系上的其他节点。</param>
public sealed record PeerReply(string From, long Sequence, bool Up, long AgeMs, string[] Contacts);
