using Orbit.Domain.Naming;

namespace Orbit.Domain.Applications;

/// <summary>应用显式认领的服务。所属命名空间由应用决定，实例上线和过期不改变归属。</summary>
public sealed record ServiceLink(string Group, string Service)
{
    /// <summary>还原服务目录中的完整键，不能只凭服务名合并不同分组。</summary>
    public ServiceKey Address(string ns) => new(ns, Group, Service);
}
