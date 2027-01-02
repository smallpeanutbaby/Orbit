namespace Orbit.Application.Runtime;

/// <summary>一个节点的运行设置和生效情况。</summary>
/// <param name="NodeId">节点标识。</param>
/// <param name="Online">节点是否在线。</param>
/// <param name="Applied">最近一次修改是否已经生效。节点离线或版本过旧时为空。</param>
/// <param name="Record">只用于此节点的设置，没有修改过时为空。</param>
public sealed record RuntimeNode(string NodeId, bool Online, bool? Applied, RuntimeRecord? Record);
