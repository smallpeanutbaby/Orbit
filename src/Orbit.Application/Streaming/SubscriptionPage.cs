namespace Orbit.Application.Streaming;

/// <summary>按接入时间倒序排列的活动订阅。一个批量监听请求可占据多行。</summary>
public sealed record SubscriptionPage(long Total, int Page, int PageSize, Subscription[] Items);
