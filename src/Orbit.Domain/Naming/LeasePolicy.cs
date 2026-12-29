namespace Orbit.Domain.Naming;

/// <summary>临时业务实例的失联和过期阈值，单位为毫秒。服务端节点有独立的续约周期。</summary>
public sealed record LeasePolicy(int UnhealthyAfterMs, int ExpireAfterMs)
{
    /// <summary>推荐续约间隔取不健康阈值的三分之一，最长 5 秒。</summary>
    public int BeatIntervalMs => Math.Min(5000, UnhealthyAfterMs / 3);
}
