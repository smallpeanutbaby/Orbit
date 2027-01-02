using Orbit.Application.Clusters;
using Orbit.Domain.Auditing;
using Orbit.Domain.Configuration;
using Orbit.Domain.Namespaces;
using Orbit.Domain.Naming;

namespace Orbit.Application.Operations;

/// <summary>控制台一次读取的结果。空间和节点属于目标集群，实例、配置和事件限定于选中的空间。</summary>
public sealed record Snapshot(
    List<Space> Spaces,
    Instance[] Instances,
    List<ConfigMetadata> Configs,
    NodeView[] Nodes,
    List<AuditEntry> Events,
    List<ServiceSettings> Services,
    List<InstanceOverride> Overrides);
