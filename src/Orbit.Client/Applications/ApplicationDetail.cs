using Orbit.Client.Services;

namespace Orbit.Client.Applications;

/// <summary>应用的运行状态和上游引用。实例包含尚未过期的不健康及停用端点，不能直接作为转发列表。</summary>
public sealed record ApplicationDetail(ApplicationInfo Application, IReadOnlyList<ServiceInstance> Instances,
    IReadOnlyList<LinkedConfig> Configs, IReadOnlyList<LinkedRelease> Releases, IReadOnlyList<string> Dependents,
    IReadOnlyList<LinkedAccount> Accounts);
