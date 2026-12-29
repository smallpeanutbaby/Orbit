namespace Orbit.Infrastructure.Persistence.Rows;

/// <summary>映射集群表中判定实例不健康和过期的两个毫秒阈值。</summary>
internal sealed class PolicyRow
{
    /// <summary>失联达到该毫秒数后，临时实例变为不健康。</summary>
    public int Unhealthy { get; set; }

    /// <summary>失联达到该毫秒数后，临时实例不再对查询可见。</summary>
    public int Expiry { get; set; }
}
