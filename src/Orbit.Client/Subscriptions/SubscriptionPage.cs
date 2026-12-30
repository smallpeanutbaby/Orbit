namespace Orbit.Client.Subscriptions;

/// <summary>按接入时间倒序排列的活动订阅，按连接和目标计数，页码从 1 开始。</summary>
public sealed record SubscriptionPage(long Total, int Page, int PageSize, IReadOnlyList<Subscription> Items);
