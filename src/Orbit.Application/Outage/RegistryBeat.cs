using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>数据库中断期间由一个节点收到的心跳。</summary>
/// <param name="Key">实例地址。</param>
/// <param name="Time">收到心跳的时间，用数据库时间推算。</param>
public sealed record RegistryBeat(InstanceKey Key, long Time);
