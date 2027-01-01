namespace Orbit.Client.Subscriptions;

/// <summary>一条在线订阅记录。应用编码由调用方声明，操作者由服务端认证，时间使用 Unix 毫秒。Pattern 为真时 Name 是匹配模式。</summary>
public sealed record Subscription(string Id, string NamespaceId, string Kind, string Group, string Name,
    string? AppId, string? ClientId, string Actor, string NodeId, long ConnectedAt, long LastSeen, string Protocol, bool Pattern = false);
