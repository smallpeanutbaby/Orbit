using Orbit.Domain.Auditing;

namespace Orbit.Application.Caching;

/// <summary>一次成功的核对。同时记录两种时钟，单调时钟在整机挂起期间停止，系统时间可能被调整，两者都没有超过时限才可以使用。</summary>
/// <param name="Stamp">核对开始时的单调时钟。</param>
/// <param name="Time">核对开始时的系统时间。</param>
/// <param name="Mark">核对时该命名空间的最后一次变更。</param>
internal sealed record CacheCheck(long Stamp, DateTimeOffset Time, ChangeMark Mark);
