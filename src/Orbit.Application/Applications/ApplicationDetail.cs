using Orbit.Domain.Applications;
using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Application.Applications;

/// <summary>同一读事务内的应用资料、实际实例、已发布配置及关联的最新审批记录。离线资源仍保留在资料里。</summary>
public sealed record ApplicationDetail(ManagedApplication Application, Instance[] Instances,
    IReadOnlyList<ConfigMetadata> Configs, IReadOnlyList<ReleaseSummary> Releases,
    string[] Dependents, IReadOnlyList<AccountLink> Accounts);
