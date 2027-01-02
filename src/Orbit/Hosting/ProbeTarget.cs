using System.Net;
using Orbit.Application.Naming;
using Orbit.Domain.Naming;
using Orbit.Http.Naming;
using Orbit.Infrastructure.Probes;

namespace Orbit.Hosting;

/// <summary>只允许部署者指定固定的实例、协议与路径。注册方不能提供出站地址或覆盖探测目标。</summary>
internal sealed record ProbeTarget(InstanceKey Key, IEndpointProbe Probe, int IntervalMs, int TimeoutMs, int Successes, int Failures)
{
    internal static ProbeTarget Read(IConfigurationSection item)
    {
        var address = new InstanceAddress(item["Service"], item["Ip"], item.GetValue<int>("Port"),
            item["NamespaceId"], item["Group"], item["Zone"]);
        var key = address.Identity();
        var interval = item.GetValue("IntervalMs", 10000);
        var timeout = item.GetValue("TimeoutMs", 2000);
        var successes = item.GetValue("Successes", 2);
        var failures = item.GetValue("Failures", 3);
        if (interval is < 500 or > 3600000 || timeout < 100 || timeout > interval ||
            successes is < 1 or > 100 || failures is < 1 or > 100)
            throw new InvalidOperationException("请检查 Orbit:HealthChecks 的间隔与阈值。");
        return new(key, Create(item, key, timeout), interval, timeout, successes, failures);
    }

    private static IEndpointProbe Create(IConfigurationSection item, InstanceKey key, int timeout)
    {
        var endpoint = new IPEndPoint(IPAddress.Parse(key.Ip), key.Port);
        var scheme = item["Scheme"] ?? "http";
        // 写了对当前协议没有作用的设置，多半是协议填错了，启动时就指出来。
        string[] unused = scheme switch
        {
            "http" or "https" => ["Username", "Password", "Database", "Query"],
            "tcp" => ["Path", "Username", "Password", "Database", "Query"],
            "mysql" => ["Path"],
            _ => throw new InvalidOperationException("Orbit:HealthChecks 的 Scheme 只能是 http、https、tcp 或 mysql。")
        };
        if (unused.FirstOrDefault(name => item[name] is not null) is { } extra)
            throw new InvalidOperationException($"Orbit:HealthChecks 的 Scheme 为 {scheme} 时不能设置 {extra}。");
        if (scheme == "tcp") return new TcpProbe(endpoint);
        if (scheme == "mysql")
        {
            var username = item["Username"];
            var query = item["Query"] ?? "SELECT 1";
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(query))
                throw new InvalidOperationException("Orbit:HealthChecks 检查 MySQL 时须设置 Username，Query 不能为空。");
            return new MySqlProbe(endpoint, username, item["Password"] ?? "", item["Database"], query, timeout);
        }
        var path = item["Path"] ?? "/health";
        if (!path.StartsWith('/') || path.StartsWith("//") || path.Any(c => char.IsControl(c) || c is '?' or '#' or '\\'))
            throw new InvalidOperationException("请检查 Orbit:HealthChecks 的路径。");
        return new HttpProbe(new UriBuilder(scheme, key.Ip, key.Port, path).Uri);
    }
}
