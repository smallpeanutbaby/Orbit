namespace Orbit.Client.Subscriptions;

/// <summary>按接入时间倒序排列的活动订阅，按连接和目标计数，页码从 1 开始。</summary>
/// <remarks>同时指定 kind=config、分组和配置键时，Versions 汇总全部页中各修订号的连接数，Latest 是正式版的修订号。其他查询中两者为空。</remarks>
public sealed record SubscriptionPage(long Total, int Page, int PageSize, IReadOnlyList<Subscription> Items,
    IReadOnlyList<RevisionCount>? Versions = null, long? Latest = null);
