namespace Orbit.Domain.Naming;

/// <summary>服务集群与网络端点共同定位实例，同一地址可分属不同服务集群。</summary>
public readonly record struct InstanceKey(ServiceKey Service, string ClusterName, string Ip, int Port);
