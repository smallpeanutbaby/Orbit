namespace Orbit.Application.Clusters;

/// <summary>一个服务端集群的节点统计，历史离线节点仍计入 TotalNodes。</summary>
public sealed record ClusterSummary(string ClusterId, int OnlineNodes, int TotalNodes);
