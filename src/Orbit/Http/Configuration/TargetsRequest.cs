using Orbit.Domain.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>灰度指定的客户端。地址支持 CIDR 网段，标签名对应一个或多个可接受的值。</summary>
internal sealed record TargetsRequest(string?[]? Ips = null, Dictionary<string, string?[]?>? Labels = null)
{
    internal CanaryTargets? ToTargets() => CanaryTargets.Create(Ips, Labels);
}
