using Orbit.Application.Naming;
using Orbit.Application.Applications;
using Orbit.Application.Configuration;
using Orbit.Application.Abstractions;
using Orbit.Domain.Auditing;
using Orbit.Domain.Clusters;
using Orbit.Domain.Configuration;
using Orbit.Domain.Namespaces;
using Orbit.Domain.Naming;

namespace Orbit.UnitTests.Support;

/// <summary>
/// 应用层测试使用的单会话存储替身。每个用例独立构造，通过调整 Now 触发超时边界。
/// 字典保存预置数据，列表记录调用意图。真实事务、跨进程锁和版本裁剪由数据库集成测试覆盖。
/// </summary>
internal sealed class TestStore : IOrbitStore, IWriteSession
{
    // 与业务实现一样，节点和实例共享会话时间。固定起点确保测试不依赖实际运行耗时。
    public IReleaseQueries Releases => ReleaseCommands;

    /// <inheritdoc />
    public IReleaseStore ReleaseCommands { get; } = new TestReleaseStore();

    public TestStore() => ApplicationCommands = new TestApplicationStore(this);

    public IApplicationQueries Applications => ApplicationCommands;
    public IApplicationStore ApplicationCommands { get; }

    public Task<List<ConfigMetadata>> ConfigMetadata(string ns) =>
        Task.FromResult(Versions.Values.Where(v => v.NamespaceId == ns)
            .Select(v => new ConfigMetadata(ns, v.Group, v.Key, v.Format, v.Revision, v.ModifiedAt,
                Descriptions.GetValueOrDefault(new(ns, v.Group, v.Key), ""))).ToList());

    public Dictionary<ConfigKey, string> Descriptions { get; } = [];

    public Task<string> ConfigDescription(ConfigKey key) => Task.FromResult(Descriptions.GetValueOrDefault(key, ""));

    public Task SaveConfigDescription(ConfigKey key, string description)
    {
        Descriptions[key] = description;
        return Task.CompletedTask;
    }

    public async Task<ConfigPage> FindConfigs(ConfigFilter filter)
    {
        var rows = (await ConfigMetadata(filter.NamespaceId)).Where(v => !filter.Deleted &&
            (filter.Group is null || filter.Group == v.Group) && (filter.Key is null || v.Key.Contains(filter.Key)) &&
            filter.Permissions.AllowsMetadata(new(v.NamespaceId, v.Group, v.Key))).OrderByDescending(v => v.Revision).ToList();
        return new(rows.Count, rows.Skip((filter.Page - 1) * filter.PageSize).Take(filter.PageSize).ToList());
    }

    public Task<ExportPage> ExportConfigs(ConfigFilter filter)
    {
        var rows = Versions.Values.Where(v => v.NamespaceId == filter.NamespaceId &&
            (filter.Group is null || filter.Group == v.Group) && (filter.Key is null || v.Key.Contains(filter.Key)) &&
            filter.Permissions.Allows(new ConfigKey(v.NamespaceId, v.Group, v.Key)))
            .OrderByDescending(v => v.Revision).ToList();
        return Task.FromResult(new ExportPage(rows.Count,
            rows.Skip((filter.Page - 1) * filter.PageSize).Take(filter.PageSize).ToList(), Descriptions));
    }

    public long Now { get; set; } = 100_000;
    public LeasePolicy Lease { get; } = new(15_000, 30_000);
    public string Cluster { get; private set; } = "";
    public string? Guard { get; private set; }
    public Dictionary<InstanceKey, Instance> Instances { get; } = [];
    public Dictionary<ConfigKey, ConfigVersion> Versions { get; } = [];
    public Dictionary<string, Space> Namespaces { get; } = [];
    public Dictionary<string, Member> Members { get; } = [];
    public List<AuditEntry> AuditLog { get; } = [];
    public List<Change> Changes { get; } = [];
    public List<bool> Sweeps { get; } = [];

    /// <summary>记录读取范围，供节点列表区分当前集群和跨集群查询。</summary>
    public Task<T> Read<T>(string cluster, Func<IReadSession, Task<T>> query, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Cluster = cluster;
        return query(this);
    }

    /// <summary>记录应用请求的保护范围，直接执行回调。测试替身不模拟数据库锁。</summary>
    public Task<T> Write<T>(string cluster, string? guard, Func<IWriteSession, Task<T>> command,
        CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Cluster = cluster;
        Guard = guard;
        return command(this);
    }

    // 故意保留过期行，让被测注册中心自行判断租约，避免在替身中重复实现过期规则。
    /// <summary>用领域时钟模拟服务目录的有效期过滤与可见范围分页。</summary>
    public Task<ServicePage> Services(ServiceFilter filter)
    {
        var names = Instances.Values.Where(h => h.NamespaceId == filter.NamespaceId && h.GroupName == filter.Group &&
                h.At(Now, Lease) is not null && filter.Permissions.Allows(h.Identity().Service))
            .Select(h => h.ServiceName).Distinct().Order(StringComparer.Ordinal).ToList();
        return Task.FromResult(new ServicePage(names.Count,
            names.Skip((filter.Page - 1) * filter.PageSize).Take(filter.PageSize).ToList()));
    }

    public Task<Instance?> Host(InstanceKey key) => Task.FromResult(Instances.GetValueOrDefault(key));
    public Task<List<Instance>> Hosts(string ns, ServiceKey? service = null) =>
        Task.FromResult(Instances.Values.Where(h => h.NamespaceId == ns &&
            (service is null || h.Identity().Service == service)).ToList());

    public Task<List<Instance>> Hosts(string ns, string group, string[] services) =>
        Task.FromResult(Instances.Values.Where(h => h.NamespaceId == ns && h.GroupName == group &&
            services.Contains(h.ServiceName)).ToList());

    public Dictionary<ServiceKey, ServiceSettings> Settings { get; } = [];
    public Task<List<ServiceSettings>> ServiceSettings(string ns, string? group = null, string[]? services = null) =>
        Task.FromResult(Settings.Values.Where(s => s.Service.NamespaceId == ns && (group is null || s.Service.GroupName == group) &&
            (services is null || services.Contains(s.Service.ServiceName))).ToList());

    public Task SaveServiceSettings(ServiceSettings settings)
    {
        Settings[settings.Service] = settings;
        return Task.CompletedTask;
    }

    public Task<bool> RemoveServiceSettings(ServiceKey service) => Task.FromResult(Settings.Remove(service));

    public Task SaveInstance(Instance host)
    {
        Instances[host.Identity()] = host;
        return Task.CompletedTask;
    }

    public Task RemoveInstance(InstanceKey key)
    {
        Instances.Remove(key);
        return Task.CompletedTask;
    }

    public Task<ConfigVersion?> Config(ConfigKey key) => Task.FromResult(Versions.GetValueOrDefault(key));
    public Task<List<ConfigVersion>> Configs(ConfigKey[] keys) =>
        Task.FromResult(keys.Where(Versions.ContainsKey).Select(key => Versions[key]).ToList());
    public Task<List<string>> ConfigNamespaces() => Task.FromResult(Versions.Keys.Select(key => key.NamespaceId).Distinct().ToList());
    public bool IsUnavailable(Exception error) => false;
    public Task<Dictionary<ConfigKey, long>> Revisions(ConfigKey[] keys) =>
        Task.FromResult(keys.Where(Versions.ContainsKey).ToDictionary(k => k, k => Versions[k].Revision));

    /// <summary>模拟发布后在同一事务内读回新版本。真实自增和历史裁剪由数据库测试验证。</summary>
    public Task Append(Change change, int historyLimit)
    {
        Changes.Add(change);
        var key = change.Key;
        if (change.Content is null) Versions.Remove(key);
        else Versions[key] = new(key.NamespaceId, key.Group, key.Name, change.Format, change.Content,
            Versions.Values.Select(v => v.Revision).DefaultIfEmpty(0).Max() + 1, Now);
        return Task.CompletedTask;
    }

    // 每个配置键最多预置一个版本，不生成数据库修订号或模拟删除标记。
    public Task<List<ConfigVersion>> History(ConfigKey key) =>
        Task.FromResult<List<ConfigVersion>>(Versions.TryGetValue(key, out var row) ? [row] : []);

    public Task<List<Space>> Spaces() => Task.FromResult(Namespaces.Values.ToList());
    // 当前实例、配置和应用会阻止删除，历史审计记录不计入判定。
    public async Task<bool> ContainsData(string ns) =>
        Instances.Keys.Any(k => k.Service.NamespaceId == ns) || Versions.Keys.Any(k => k.NamespaceId == ns)
        || (await Applications.List(ns)).Count != 0;

    public Task PutSpace(Space space)
    {
        Namespaces[space.NamespaceId] = space;
        return Task.CompletedTask;
    }

    public Task DropSpace(string ns)
    {
        Namespaces.Remove(ns);
        return Task.CompletedTask;
    }

    public Task<List<AuditEntry>> Events(string ns) =>
        Task.FromResult(AuditLog.Where(e => e.NamespaceId == ns).ToList());

    public Task<Dictionary<string, long>> ChangeCursors(string[] namespaces) =>
        Task.FromResult(AuditLog.Where(e => namespaces.Contains(e.NamespaceId))
            .GroupBy(e => e.NamespaceId).ToDictionary(g => g.Key, g => g.Max(e => e.Id)));

    public Task<Dictionary<string, long>> FirstChanges(string[] namespaces, long after) =>
        Task.FromResult(AuditLog.Where(e => e.Id > after && namespaces.Contains(e.NamespaceId))
            .GroupBy(e => e.NamespaceId).ToDictionary(g => g.Key, g => g.Min(e => e.CreatedAt)));

    /// <summary>按发生顺序记录操作，便于检查事件、操作者和目标之间的对应关系。</summary>
    public Task Audit(string ns, string action, string target, string actor)
    {
        AuditLog.Add(new(AuditLog.Count + 1, ns, action, target, actor, Now, "node-1"));
        return Task.CompletedTask;
    }

    public Task<List<Member>> Nodes(bool allClusters = false) =>
        Task.FromResult(Members.Values.Where(m => allClusters || m.ClusterId == Cluster).ToList());

    public Task SaveNode(Member node)
    {
        Members[node.NodeId] = node;
        return Task.CompletedTask;
    }

    /// <summary>只有当前会话可以释放节点，旧进程退出不能删除接管者的记录。</summary>
    public Task ReleaseNode(string nodeId, string sessionId)
    {
        if (Members.TryGetValue(nodeId, out var member) && member.SessionId == sessionId)
            Members.Remove(nodeId);
        return Task.CompletedTask;
    }

    /// <summary>记录清理请求是否要求重置所有临时实例，供单机和集群模式对比。</summary>
    public Task Sweep(bool resetEphemeral)
    {
        Sweeps.Add(resetEphemeral);
        return Task.CompletedTask;
    }

    public Task<Member?> Node(string nodeId) => Task.FromResult(Members.GetValueOrDefault(nodeId));

    public Task DropNode(string nodeId)
    {
        Members.Remove(nodeId);
        return Task.CompletedTask;
    }

    public Task<List<AuditEntry>> AuditPage(string ns, long? before, int limit) => Task.FromResult(
        AuditLog.Where(e => e.NamespaceId == ns && (before is null || e.Id < before))
            .OrderByDescending(e => e.Id).Take(limit).ToList());

    private readonly Dictionary<string, ConfigQuota> _quotas = [];

    public Task<ConfigQuota?> Quota(string ns) => Task.FromResult(_quotas.GetValueOrDefault(ns));

    public Task<ConfigQuota> MeasureQuota(string ns) => Task.FromResult(_quotas.GetValueOrDefault(ns) ??
        Versions.Values.Where(v => v.NamespaceId == ns)
            .Aggregate(new ConfigQuota(ns, 0, 0, 0, 0), (q, v) => q.Replace(null, v.Content)));

    public Task SaveQuota(ConfigQuota quota)
    {
        if (quota.MaxKeys == 0 && quota.MaxBytes == 0) _quotas.Remove(quota.NamespaceId);
        else _quotas[quota.NamespaceId] = quota;
        return Task.CompletedTask;
    }

    public Task<WriteFence?> Fence() => Task.FromResult<WriteFence?>(null);
}
