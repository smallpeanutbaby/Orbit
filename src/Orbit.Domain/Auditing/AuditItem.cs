namespace Orbit.Domain.Auditing;

/// <summary>一次成批写入中的一条审计。空间、时间和入口节点由同一事务统一提供。</summary>
public sealed record AuditItem(string Action, string Target, string Actor);
