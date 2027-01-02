using Orbit.Application.Runtime;
using Orbit.Application.Abstractions;
using Orbit.Application.Applications;
using Orbit.Application.Configuration;
using Orbit.Application.Naming;
using Orbit.Domain.Auditing;
using Orbit.Domain.Clusters;
using Orbit.Domain.Configuration;
using Orbit.Domain.Namespaces;
using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>
/// 数据库中断期间代替数据库会话，只提供注册、续约和查询临时实例用到的操作，其余操作按数据库不可用处理。
/// 变更先记在会话中，回调成功后才一起生效。全部操作同步完成，可以在持锁时执行。
/// </summary>
internal sealed class RegistryCopySession(RegistryCopy copy) : IWriteSession
{
    /// <summary>写入的实例，空值表示移除。</summary>
    internal Dictionary<InstanceKey, Instance?> Changes { get; } = [];

    /// <summary>收到心跳的实例。</summary>
    internal HashSet<InstanceKey> Beats { get; } = [];

    /// <summary>应用提交的值有变化的运维设置。</summary>
    internal List<InstanceOverride> Covers { get; } = [];

    /// <summary>以审计目标为键，恢复后写入审计的动作。</summary>
    internal Dictionary<string, AuditItem> Actions { get; } = new(StringComparer.Ordinal);

    public bool IsCopy => true;
    public long Now { get; } = copy.Now;
    public LeasePolicy Lease => copy.Lease;

    private static StorageUnavailableException Refused() => new();

    private List<Instance> Select(string ns, Func<string, string, bool> match) =>
        copy.Spaces.GetValueOrDefault(ns) is not { } space ? [] :
        [.. space.Services.Where(service => match(service.Key.Group, service.Key.Service)).SelectMany(service => service.Value.Values).Select(copy.View)];

    private List<Instance> Select(IEnumerable<InstanceKey> keys) => [.. keys.Select(copy.Find).OfType<HeldInstance>().Select(copy.View)];

    public Task<Instance?> Host(InstanceKey key) => Task.FromResult(Select([key]).FirstOrDefault());
    public Task<List<Instance>> Hosts(string ns, ServiceKey? service = null) => Task.FromResult(
        Select(ns, (group, name) => service is not { } key || key.GroupName == group && key.ServiceName == name));
    public Task<List<Instance>> Hosts(string ns, string group, string[] services)
    {
        var space = copy.Spaces.GetValueOrDefault(ns);
        return Task.FromResult(services.Distinct(StringComparer.Ordinal)
            .SelectMany(name => space?.Services.GetValueOrDefault((group, name))?.Values.Select(copy.View) ?? []).ToList());
    }
    public Task<List<Instance>> HostsByPrefix(string ns, string group, string prefix) => Task.FromResult(
        Select(ns, (found, name) => found == group && name.StartsWith(prefix, StringComparison.Ordinal)));
    public Task<List<Instance>> LockInstances(IReadOnlyCollection<InstanceKey> keys) => Task.FromResult(Select(keys));
    public Task<List<Instance>> LockFreeInstances(IReadOnlyCollection<InstanceKey> keys) => Task.FromResult(Select(keys));

    public Task<List<InstanceOverride>> Overrides(string ns, ServiceKey? service = null) => throw Refused();
    public Task<List<InstanceOverride>> Overrides(IReadOnlyCollection<InstanceKey> keys) =>
        Task.FromResult(keys.Select(copy.Cover).OfType<InstanceOverride>().ToList());

    public Task<List<ServiceSettings>> ServiceSettings(string ns, string? group = null, string[]? services = null) =>
        Task.FromResult((copy.Spaces.GetValueOrDefault(ns)?.Settings.Values ?? Enumerable.Empty<ServiceSettings>())
            .Where(item => (group is null || item.Service.GroupName == group) && services?.Contains(item.Service.ServiceName) != false).ToList());

    public Task<ServicePage> Services(ServiceFilter filter)
    {
        if (copy.Spaces.GetValueOrDefault(filter.NamespaceId) is not { } space) return Task.FromResult(new ServicePage(0, []));
        var allowed = filter.AllowedNames()?.ToHashSet(StringComparer.Ordinal);
        var names = space.Services.Where(service => service.Value.Values.Any(held => copy.View(held).At(Now, Lease) is not null))
            .Select(service => service.Key).Concat(space.Settings.Keys)
            .Where(key => key.Group == filter.Group && allowed?.Contains(key.Service) != false)
            .Select(key => key.Service).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return Task.FromResult(new ServicePage(names.Count, [.. names.Skip((filter.Page - 1) * filter.PageSize).Take(filter.PageSize)]));
    }

    public Task AddInstances(IReadOnlyCollection<Instance> hosts)
    {
        foreach (var host in hosts) SaveInstance(host);
        return Task.CompletedTask;
    }

    public Task SaveInstance(Instance host)
    {
        // 持久实例和它们的健康状态以数据库为准，中断期间不能修改。
        if (!host.Ephemeral) throw Refused();
        Changes[host.Identity()] = host;
        return Task.CompletedTask;
    }

    // 中断期间不接受新的连接。
    public Task<Dictionary<InstanceKey, string>> InstanceConnections(IReadOnlyCollection<InstanceKey> keys) => throw Refused();

    public Task RenewInstances(IReadOnlyCollection<InstanceKey> keys, string? connection = null)
    {
        Beats.UnionWith(keys);
        return Task.CompletedTask;
    }

    public Task RemoveInstances(IReadOnlyCollection<InstanceKey> keys)
    {
        foreach (var key in keys) Changes[key] = null;
        return Task.CompletedTask;
    }

    public Task SaveOverride(InstanceOverride item)
    {
        Covers.Add(item);
        return Task.CompletedTask;
    }

    public Task RemoveOverrides(IReadOnlyCollection<InstanceKey> keys) => keys.Count == 0 ? Task.CompletedTask : throw Refused();

    public Task Audit(string ns, string action, string target, string actor) => Audit(ns, [new(action, target, actor)]);
    public Task Audit(string ns, IReadOnlyCollection<AuditItem> items)
    {
        foreach (var item in items) Actions[item.Target] = item;
        return Task.CompletedTask;
    }

    /// <summary>用负数表示中断期间的变更位置，恢复后一定与数据库中的位置不同，订阅会重新读取。</summary>
    public Task<Dictionary<string, long>> ChangeCursors(string[] namespaces) => Task.FromResult(
        namespaces.ToDictionary(ns => ns, ns => copy.Spaces.GetValueOrDefault(ns)?.Cursor ?? -1, StringComparer.Ordinal));
    public Task<Dictionary<string, long>> FirstChanges(string[] namespaces, long after) => Task.FromResult(new Dictionary<string, long>());

    public IReleaseQueries Releases => throw Refused();
    public IReleaseStore ReleaseCommands => throw Refused();
    public IApplicationQueries Applications => throw Refused();
    public IApplicationStore ApplicationCommands => throw Refused();
    public Task<List<ServiceKey>> ServiceNames(string ns) => Task.FromResult(
        (copy.Spaces.GetValueOrDefault(ns)?.Services.Keys.Select(key => new ServiceKey(ns, key.Group, key.Service)) ?? []).ToList());
    public Task<List<string>> InstanceNamespaces() => throw Refused();
    public Task<Dictionary<InstanceKey, long>> SilentInstances() => throw Refused();
    public Task SaveServiceSettings(ServiceSettings settings) => throw Refused();
    public Task<bool> RemoveServiceSettings(ServiceKey service) => throw Refused();
    public Task<ConfigVersion?> Config(ConfigKey key) => throw Refused();
    public Task<List<ConfigVersion>> Configs(ConfigKey[] keys) => throw Refused();
    public Task<List<string>> ConfigNamespaces() => throw Refused();
    public Task<List<ConfigMetadata>> ConfigMetadata(string ns) => throw Refused();
    public Task<ConfigPage> FindConfigs(ConfigFilter filter) => throw Refused();
    public Task<ExportPage> ExportConfigs(ConfigFilter filter) => throw Refused();
    public Task<string> ConfigDescription(ConfigKey key) => throw Refused();
    public Task SaveConfigDescription(ConfigKey key, string description) => throw Refused();
    public Task<List<ConfigVersion>> History(ConfigKey key) => throw Refused();
    public Task<Dictionary<ConfigKey, long>> Revisions(ConfigKey[] keys) => throw Refused();
    public Task<Dictionary<ConfigKey, long>> RevisionsByPrefix(string ns, string group, string prefix) => throw Refused();
    public Task<ConfigState> ConfigState(string ns, ConfigKey[] keys) => throw Refused();
    public Task<List<ConfigVersion>> Append(IReadOnlyCollection<Change> changes, int historyLimit) => throw Refused();
    public Task<ConfigQuota?> Quota(string ns) => throw Refused();
    public Task<ConfigQuota> MeasureQuota(string ns) => throw Refused();
    public Task SaveQuota(ConfigQuota quota) => throw Refused();
    public Task<WriteFence?> Fence() => throw Refused();
    public Task<List<Member>> Nodes(bool allClusters = false) => throw Refused();
    public Task<Member?> Node(string nodeId) => throw Refused();
    public Task SaveNode(Member node) => throw Refused();
    public Task ReleaseNode(string nodeId, string sessionId) => throw Refused();
    public Task DropNode(string nodeId) => throw Refused();
    public Task<List<RuntimeRecord>> RuntimeRecords(string? nodeId = null) => throw Refused();
    public Task SaveRuntimeRecord(RuntimeRecord record) => throw Refused();
    public Task<List<Space>> Spaces() => throw Refused();
    public Task PutSpace(Space space) => throw Refused();
    public Task DropSpace(string ns) => throw Refused();
    public Task<bool> ContainsData(string ns) => throw Refused();
    public Task<List<AuditEntry>> Events(string ns) => throw Refused();
    public Task<Dictionary<string, ChangeMark>> LastChanges(string[] namespaces) => throw Refused();
    public Task<Dictionary<string, List<CommittedChange>?>> ChangesSince(IReadOnlyDictionary<string, ChangeMark> marks) => throw Refused();
    public Task<Dictionary<string, long>> ChangeTimes(string ns, long after, long since) => throw Refused();
    public Task<List<AuditEntry>> AuditPage(string ns, long? before, int limit) => throw Refused();
    public Task Sweep(bool resetEphemeral) => throw Refused();
}
