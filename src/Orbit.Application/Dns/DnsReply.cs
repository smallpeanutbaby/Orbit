namespace Orbit.Application.Dns;

/// <summary>一次查询的答复。</summary>
/// <param name="Code">结果。</param>
/// <param name="Answers">记录。超出长度时只返回放得下的部分，并请对方改用 TCP。</param>
/// <param name="Extra">附带的地址，放不下时省略。</param>
/// <param name="Zone">没有记录时附带的区域信息，对方据此缓存结果。</param>
public sealed record DnsReply(DnsCode Code, IReadOnlyList<DnsRecord> Answers, IReadOnlyList<DnsRecord> Extra, DnsRecord? Zone = null)
{
    /// <summary>只有结果，没有记录。</summary>
    public static DnsReply Of(DnsCode code) => new(code, [], []);
}
