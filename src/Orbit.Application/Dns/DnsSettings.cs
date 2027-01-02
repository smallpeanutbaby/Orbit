namespace Orbit.Application.Dns;

/// <summary>通过 DNS 提供服务地址的范围。</summary>
/// <param name="Suffix">名称的后缀，只答复以此结尾的查询。</param>
/// <param name="Namespaces">允许查询的命名空间。查询时省略命名空间表示第一个。</param>
/// <param name="TtlSeconds">调用方可以缓存结果的秒数。</param>
public sealed record DnsSettings(string Suffix, IReadOnlyList<string> Namespaces, int TtlSeconds)
{
    /// <summary>检查后缀、命名空间和缓存时间。</summary>
    /// <exception cref="InvalidOperationException">取值不符合要求。</exception>
    public DnsSettings Check()
    {
        if (Suffix.Length is 0 or > 100 || Suffix.Split('.').Any(label => label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' ||
                !label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new InvalidOperationException("Orbit__Dns__Suffix 须为不带首尾点的域名，例如 orbit 或 svc.example.com。");
        if (Namespaces.Count == 0 || Namespaces.Any(ns => ns.Length is 0 or > 200))
            throw new InvalidOperationException("Orbit__Dns__Namespaces 须为逗号分隔的命名空间 ID，至少一个。");
        if (TtlSeconds is < 0 or > 300) throw new InvalidOperationException("Orbit__Dns__TtlSeconds 须为 0 到 300。");
        return this;
    }
}
