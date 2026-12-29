namespace Orbit.Domain.Auditing;

/// <summary>审计摘要只记录操作目标及来源。Actor 表示登录角色，NodeId 表示接收请求的节点。</summary>
public sealed record AuditEntry(
    long Id,
    string NamespaceId,
    string Action,
    string Target,
    string Actor,
    long CreatedAt,
    string NodeId);
