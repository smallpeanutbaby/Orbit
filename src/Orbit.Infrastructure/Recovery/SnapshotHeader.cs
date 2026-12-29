namespace Orbit.Infrastructure.Recovery;

/// <summary>格式版本独立于应用版本。来源集群、数据库时间与租约策略均受认证保护。</summary>
internal sealed record SnapshotHeader(int Format, string Cluster, long Timestamp, int Unhealthy, int Expire);
