namespace Orbit.Application.Abstractions;

/// <summary>经过入口授权的目标集群和实际操作人，贯穿用例和审计。</summary>
public readonly record struct UserScope(string ClusterId, string Actor);
