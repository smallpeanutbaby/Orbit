namespace Orbit.Application.Caching;

/// <summary>节点用多少内存保留最近读过的配置和实例列表。为零时每次读取都访问数据库。</summary>
/// <param name="MaxBytes">按内容估算的内存上限，超出时移除最久没有读过的内容。</param>
public sealed record CachePolicy(long MaxBytes)
{
    /// <summary>不在内存中保留内容。</summary>
    public static CachePolicy Disabled { get; } = new(0);

    /// <summary>是否保留读过的内容。</summary>
    public bool Enabled => MaxBytes > 0;
}
