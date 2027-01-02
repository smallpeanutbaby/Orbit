namespace Orbit.Application.Dns;

/// <summary>用到的记录类型，其他类型按没有记录处理。</summary>
public enum DnsType : ushort
{
    /// <summary>IPv4 地址。</summary>
    A = 1,
    /// <summary>区域信息，也用来说明没有记录的结果可以缓存多久。</summary>
    Soa = 6,
    /// <summary>IPv6 地址。</summary>
    Aaaa = 28,
    /// <summary>地址、端口和权重。</summary>
    Srv = 33,
    /// <summary>扩展信息，说明对方能接收的最大长度。</summary>
    Opt = 41
}
