namespace Orbit.Application.Applications;

/// <summary>应用管理员明确声明的依赖方向，Source 消费 Target 提供的能力。</summary>
public sealed record ApplicationEdge(string Source, string Target);
