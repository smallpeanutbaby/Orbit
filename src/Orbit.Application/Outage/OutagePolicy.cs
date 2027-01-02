namespace Orbit.Application.Outage;

/// <summary>数据库中断期间使用内存副本的限制。</summary>
/// <param name="Limit">最后一次与数据库核对之后，副本还能使用多久。为零时不保留副本。</param>
/// <param name="CacheBytes">配置正文最多占用的内存。</param>
public sealed record OutagePolicy(TimeSpan Limit, long CacheBytes)
{
    /// <summary>不保留副本，数据库中断时读取直接失败。</summary>
    public static OutagePolicy Disabled { get; } = new(TimeSpan.Zero, 0);

    /// <summary>数据库中断时是否用内存登记临时实例、查询服务。</summary>
    public bool Services { get; init; } = true;

    /// <summary>是否需要在后台维护副本。</summary>
    public bool Enabled => Limit > TimeSpan.Zero;
}
