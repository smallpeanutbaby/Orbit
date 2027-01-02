using Orbit.Application.Naming;
using Orbit.Domain.Naming;

namespace Orbit.Application.Abstractions;

/// <summary>返回存储中的实例原始状态，调用方负责按当前时间过滤过期记录。</summary>
public interface IInstanceQueries
{
    /// <summary>在当前会话内按授权、分组和租约过滤服务，去重后返回总数与指定页。</summary>
    Task<ServicePage> Services(ServiceFilter filter);

    /// <summary>列出命名空间内有实例记录的全部服务，可能包含实例已经过期的服务。</summary>
    Task<List<ServiceKey>> ServiceNames(string ns);

    /// <summary>列出保存过实例、运维设置或服务设置的命名空间。</summary>
    Task<List<string>> InstanceNamespaces();

    /// <summary>查找已经失联、尚未移除的临时实例，返回它们的最后心跳时间。</summary>
    Task<Dictionary<InstanceKey, long>> SilentInstances();

    /// <summary>读取已保存的服务设置，没有保存过的服务不出现在结果中。</summary>
    /// <param name="ns">命名空间。</param>
    /// <param name="group">省略时返回整个命名空间的设置。</param>
    /// <param name="services">分组内的服务名，省略时不限。</param>
    Task<List<ServiceSettings>> ServiceSettings(string ns, string? group = null, string[]? services = null);

    /// <summary>读取命名空间内的运维设置，可以限定到一个服务。</summary>
    Task<List<InstanceOverride>> Overrides(string ns, ServiceKey? service = null);

    /// <summary>读取指定实例的运维设置，没有保存过的实例不出现在结果中。</summary>
    Task<List<InstanceOverride>> Overrides(IReadOnlyCollection<InstanceKey> keys);

    /// <summary>按完整键查询单个端点，写事务还要防止并发修改同一实例。</summary>
    Task<Instance?> Host(InstanceKey key);

    /// <summary>查询命名空间的实例，可选定具体分组和服务名。</summary>
    Task<List<Instance>> Hosts(string ns, ServiceKey? service = null);

    /// <summary>一次查询同一分组内的多个服务，结果不保证顺序。</summary>
    Task<List<Instance>> Hosts(string ns, string group, string[] services);

    /// <summary>查询同一分组内服务名以指定内容开头的全部实例，空字符串表示整个分组。</summary>
    Task<List<Instance>> HostsByPrefix(string ns, string group, string prefix);
}
