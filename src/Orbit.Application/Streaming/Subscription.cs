namespace Orbit.Application.Streaming;

/// <summary>订阅目录的一行。时间为数据库 Unix 毫秒，用户名来自认证结果，目录中不含凭据和正文。Pattern 为真时 Name 是匹配模式。</summary>
/// <remarks>Revision 是已经通知此连接的修订号，长轮询则是客户端说明的修订号。State 与当前内容比较得出。</remarks>
public sealed record Subscription(string Id, string NamespaceId, string Kind, string Group, string Name,
    string? AppId, string? ClientId, string Actor, string NodeId, long ConnectedAt, long LastSeen, string Protocol, bool Pattern = false,
    long? Revision = null, RevisionState? State = null);
