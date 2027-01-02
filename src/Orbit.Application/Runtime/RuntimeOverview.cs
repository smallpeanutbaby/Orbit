namespace Orbit.Application.Runtime;

/// <summary>整个集群的运行设置。</summary>
/// <param name="Cluster">用于全部节点的设置，没有修改过时为空。</param>
/// <param name="Nodes">各节点的设置和生效情况。</param>
public sealed record RuntimeOverview(RuntimeRecord? Cluster, RuntimeNode[] Nodes);
