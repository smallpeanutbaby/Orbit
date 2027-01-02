namespace Orbit.Client.Subscriptions;

/// <summary>收到同一修订号的连接数。Revision 为空表示按模式订阅或还没有通知过，State 的取值与 <see cref="Subscription"/> 相同。</summary>
public sealed record RevisionCount(long? Revision, long Clients, string? State = null);
