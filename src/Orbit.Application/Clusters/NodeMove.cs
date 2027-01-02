namespace Orbit.Application.Clusters;

/// <summary>平衡连接时对一个节点的安排。</summary>
/// <param name="NodeId">节点标识。</param>
/// <param name="Streams">平衡之前的 SSE 连接数。</param>
/// <param name="Move">需要迁出的连接数，为 0 时不变。</param>
public sealed record NodeMove(string NodeId, long Streams, long Move);
