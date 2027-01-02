using Orbit.Domain.Auditing;
using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>一个命名空间在内存中的实例、运维设置和服务设置。</summary>
internal sealed class RegistrySpace
{
    internal Dictionary<(string Group, string Service), Dictionary<InstanceKey, HeldInstance>> Services { get; } = [];
    internal Dictionary<InstanceKey, InstanceOverride> Covers { get; private set; } = [];
    internal Dictionary<(string Group, string Service), ServiceSettings> Settings { get; private set; } = [];

    /// <summary>最近一次核对时数据库中的最后一次变更。</summary>
    internal ChangeMark Mark { get; set; } = ChangeMark.None;

    /// <summary>下次完整读取的时刻，使用单调时钟。覆盖直接修改数据库等不留审计的变更。</summary>
    internal long FullAt { get; set; }

    /// <summary>中断期间的变更位置。使用负数，不会与数据库中的审计编号相同。</summary>
    internal long Cursor { get; set; } = -1;

    internal IEnumerable<HeldInstance> Hosts => Services.Values.SelectMany(service => service.Values);

    internal HeldInstance? Find(InstanceKey key) =>
        Services.GetValueOrDefault((key.Service.GroupName, key.Service.ServiceName))?.GetValueOrDefault(key);

    internal void Put(HeldInstance held)
    {
        var key = (held.Host.GroupName, held.Host.ServiceName);
        if (!Services.TryGetValue(key, out var service)) Services[key] = service = [];
        service[held.Host.Identity()] = held;
    }

    internal void Remove(InstanceKey key)
    {
        var service = (key.Service.GroupName, key.Service.ServiceName);
        if (Services.TryGetValue(service, out var hosts) && hosts.Remove(key) && hosts.Count == 0) Services.Remove(service);
    }

    /// <summary>用刚读到的实例替换整个命名空间。</summary>
    internal void Replace(IEnumerable<Instance> hosts)
    {
        Services.Clear();
        foreach (var host in hosts) Put(new(host));
    }

    /// <summary>用刚读到的实例替换指定的服务，没有实例的服务随之移除。</summary>
    internal void Replace(IEnumerable<(string Group, string Service)> services, IEnumerable<Instance> hosts)
    {
        foreach (var service in services) Services.Remove(service);
        foreach (var host in hosts) Put(new(host));
    }

    internal void Replace(IEnumerable<InstanceOverride> covers, IEnumerable<ServiceSettings> settings)
    {
        Covers = covers.ToDictionary(cover => cover.Key);
        Settings = settings.ToDictionary(item => (item.Service.GroupName, item.Service.ServiceName));
    }
}
