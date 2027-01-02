using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>内存中的一个实例。Host 已经包含运维设置。</summary>
internal sealed class HeldInstance(Instance host)
{
    internal Instance Host { get; set; } = host;

    /// <summary>已知的最近一次心跳。</summary>
    internal long BeatAt { get; set; } = host.LastBeat;

    /// <summary>数据库中断之前就已经失联，不能因为中断而恢复为健康。</summary>
    internal bool Silent { get; set; }

    /// <summary>
    /// 换算出可以按租约判断的实例。中断期间的心跳可能发到了暂时联系不上的节点，
    /// 因此从 countFrom 开始才计算失联时间，也不计入最近 waiting 毫秒。
    /// </summary>
    internal Instance View(long now, long countFrom, long waiting) => Host.Ephemeral
        ? Host with { LastBeat = Silent ? BeatAt : Math.Min(now - waiting, Math.Max(BeatAt, countFrom)) + waiting } : Host;
}
