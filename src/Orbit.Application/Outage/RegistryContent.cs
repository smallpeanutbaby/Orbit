using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>从一个命名空间读到的内容。</summary>
/// <param name="NamespaceId">命名空间。</param>
/// <param name="Services">读取的服务，为空时表示整个命名空间。</param>
/// <param name="Hosts">这些服务的全部实例。</param>
/// <param name="Covers">命名空间内的全部运维设置。</param>
/// <param name="Settings">命名空间内的全部服务设置。</param>
internal sealed record RegistryContent(string NamespaceId, (string Group, string Service)[]? Services, List<Instance> Hosts,
    List<InstanceOverride> Covers, List<ServiceSettings> Settings);
