using Orbit.Domain.Naming;
using Orbit.Http.Naming;

namespace Orbit.Hosting;

/// <summary>只允许部署者指定固定的实例、协议与路径。注册方不能提供出站地址或覆盖探测目标。</summary>
internal sealed record ProbeTarget(InstanceKey Key, Uri Endpoint, int IntervalMs, int TimeoutMs, int Successes, int Failures)
{
    internal static ProbeTarget Read(IConfigurationSection item)
    {
        var address = new InstanceAddress(item["Service"], item["Ip"], item.GetValue<int>("Port"),
            item["NamespaceId"], item["Group"], item["Zone"]);
        var key = address.Identity();
        var scheme = item["Scheme"] ?? "http";
        var path = item["Path"] ?? "/health";
        var interval = item.GetValue("IntervalMs", 10000);
        var timeout = item.GetValue("TimeoutMs", 2000);
        var successes = item.GetValue("Successes", 2);
        var failures = item.GetValue("Failures", 3);
        if (scheme is not ("http" or "https") || !path.StartsWith('/') || path.StartsWith("//") ||
            path.Any(c => char.IsControl(c) || c is '?' or '#' or '\\') ||
            interval is < 500 or > 3600000 || timeout < 100 || timeout > interval ||
            successes is < 1 or > 100 || failures is < 1 or > 100)
            throw new InvalidOperationException("请检查 Orbit:HealthChecks 的协议、路径、间隔与阈值。");
        var endpoint = new UriBuilder(scheme, key.Ip, key.Port, path).Uri;
        return new(key, endpoint, interval, timeout, successes, failures);
    }
}
