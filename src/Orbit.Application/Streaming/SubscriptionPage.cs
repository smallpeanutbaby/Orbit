namespace Orbit.Application.Streaming;

/// <summary>按接入时间倒序排列的活动订阅。一个批量监听请求可占据多行。</summary>
/// <remarks>只查询一个配置的监听者时，Versions 汇总全部页的修订号，Latest 是正式版的修订号，配置不存在时为 0。</remarks>
public sealed record SubscriptionPage(long Total, int Page, int PageSize, Subscription[] Items,
    RevisionCount[]? Versions = null, long? Latest = null);
