namespace Orbit.Client.Applications;

/// <summary>Source 依赖 Target，两者都是应用编码。</summary>
public sealed record ApplicationEdge(string Source, string Target);
