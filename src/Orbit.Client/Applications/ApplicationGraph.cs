namespace Orbit.Client.Applications;

/// <summary>访问者在同一空间内可见的应用和拓扑。遍历依赖时需考虑双向引用。</summary>
public sealed record ApplicationGraph(IReadOnlyList<ApplicationInfo> Items, IReadOnlyList<ApplicationEdge> Edges);
