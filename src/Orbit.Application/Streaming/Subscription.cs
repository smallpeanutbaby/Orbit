namespace Orbit.Application.Streaming;

/// <summary>订阅目录的一行。时间为数据库 Unix 毫秒，用户名来自认证结果，目录中不含凭据和正文。Pattern 为真时 Name 是匹配模式。</summary>
public sealed record Subscription(string Id, string NamespaceId, string Kind, string Group, string Name,
    string? AppId, string? ClientId, string Actor, string NodeId, long ConnectedAt, long LastSeen, string Protocol, bool Pattern = false);
