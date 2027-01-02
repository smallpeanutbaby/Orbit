namespace Orbit.Domain.Auditing;

/// <summary>一次已提交变更的动作和对象，取自同一事务写入的审计。</summary>
public sealed record CommittedChange(string NamespaceId, string Action, string Target);
