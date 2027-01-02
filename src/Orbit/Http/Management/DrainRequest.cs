namespace Orbit.Http.Management;

/// <summary>要求节点迁出全部连接，或者取消。</summary>
internal sealed record DrainRequest(string? NodeId, bool? Draining);
