namespace Orbit.Client.Subscriptions;

/// <summary>一条在线订阅记录。应用编码由调用方声明，操作者由服务端认证，时间使用 Unix 毫秒。Pattern 为真时 Name 是匹配模式。</summary>
/// <remarks>
/// Revision 是已经通知此连接的配置修订号，服务订阅、按模式订阅和 0.0.7 之前的节点为空。State 为 current、canary 或 behind，
/// 分别表示与正式版相同、正在灰度、还没有收到最新内容。
/// </remarks>
public sealed record Subscription(string Id, string NamespaceId, string Kind, string Group, string Name,
    string? AppId, string? ClientId, string Actor, string NodeId, long ConnectedAt, long LastSeen, string Protocol, bool Pattern = false,
    long? Revision = null, string? State = null);
