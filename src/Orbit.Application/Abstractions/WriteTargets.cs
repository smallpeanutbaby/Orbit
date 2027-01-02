using Orbit.Domain.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Application.Abstractions;

/// <summary>
/// 开始写事务时已经知道要修改的内容。存储在取得写锁和数据库时间的同一次往返中读取它们，
/// 回调随后把同一个集合传给对应的方法即可得到结果。只影响往返次数，不影响结果。
/// </summary>
/// <param name="Instances">随后由 <see cref="IWriteSession.LockInstances"/> 读取并锁定的实例。</param>
/// <param name="FreeInstances">随后由 <see cref="IWriteSession.LockFreeInstances"/> 读取并锁定的实例。</param>
/// <param name="Configs">随后由 <see cref="IWriteSession.ConfigState"/> 读取的配置。</param>
public sealed record WriteTargets(InstanceKey[]? Instances = null, InstanceKey[]? FreeInstances = null, ConfigKey[]? Configs = null);
