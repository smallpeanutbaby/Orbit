using Orbit.Application.Runtime;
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
    public Dictionary<string, RuntimeRecord> RuntimeSettings { get; } = [];
    public List<AuditEntry> AuditLog { get; } = [];
    public List<Change> Changes { get; } = [];
    public List<bool> Sweeps { get; } = [];

    /// <summary>记录读取范围，供节点列表区分当前集群和跨集群查询。</summary>
    public async Task<T> Read<T>(string cluster, Func<IReadSession, Task<T>> query, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _reads);
        Reading.Release();
        if (ReadGate is { } gate) await gate;
        Cluster = cluster;
        return await query(this);
    }

    /// <summary>设置后，只读事务开始时先等它完成，让测试控制哪些请求进入同一批。</summary>
    public Task? ReadGate { get; set; }

    /// <summary>每个只读事务开始时释放一次。</summary>
    public SemaphoreSlim Reading { get; } = new(0);

    /// <summary>只读事务的总数。</summary>
    public int Reads => _reads;

    private int _reads;

    /// <summary>正文损坏、无法解密的配置。读取涉及它们的整条查询都会失败。</summary>
    public HashSet<ConfigKey> Damaged { get; } = [];

    /// <summary>设置后，写事务开始时先等它完成，让测试控制哪些请求进入同一批。</summary>
    public Task? Gate { get; set; }

    /// <summary>每个写事务开始时释放一次。</summary>
    public SemaphoreSlim Entered { get; } = new(0);

    /// <summary>写事务的总数。</summary>
    public int Writes => _writes;

    private int _writes;
    private readonly SemaphoreSlim _turn = new(1);

    /// <summary>记录应用请求的保护范围，直接执行回调。测试替身不模拟数据库锁。</summary>
    public async Task<T> Write<T>(string cluster, string? guard, Func<IWriteSession, Task<T>> command,
        CancellationToken cancel, WriteTargets? targets = null)
    {
        cancel.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _writes);
        Entered.Release();
        if (Gate is { } gate) await gate;
        Cluster = cluster;
        Guard = guard;
        // 字典不支持并发修改。
        await _turn.WaitAsync(cancel);
        try { return await command(this); }
        finally { _turn.Release(); }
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

    public Task<List<ServiceKey>> ServiceNames(string ns) =>
        Task.FromResult(Instances.Keys.Select(key => key.Service).Where(key => key.NamespaceId == ns).Distinct().ToList());

    public Task<List<string>> InstanceNamespaces() =>
        Task.FromResult(Instances.Keys.Select(key => key.Service.NamespaceId).Concat(Settings.Keys.Select(key => key.NamespaceId)).Distinct().ToList());

    public Task<Dictionary<InstanceKey, long>> SilentInstances() =>
        Task.FromResult(Instances.Where(item => item.Value.Ephemeral && Now - item.Value.LastBeat >= Lease.UnhealthyAfterMs)
            .ToDictionary(item => item.Key, item => item.Value.LastBeat));

    public Task<Instance?> Host(InstanceKey key) => Task.FromResult(Instances.GetValueOrDefault(key));
    public Task<List<Instance>> Hosts(string ns, ServiceKey? service = null) =>
        Task.FromResult(Instances.Values.Where(h => h.NamespaceId == ns &&
            (service is null || h.Identity().Service == service)).ToList());

    public Task<List<Instance>> Hosts(string ns, string group, string[] services) =>
        Task.FromResult(Instances.Values.Where(h => h.NamespaceId == ns && h.GroupName == group &&
            services.Contains(h.ServiceName)).ToList());

    public Task<List<Instance>> HostsByPrefix(string ns, string group, string prefix) =>
        Task.FromResult(Instances.Values.Where(h => h.NamespaceId == ns && h.GroupName == group &&
            h.ServiceName.StartsWith(prefix, StringComparison.Ordinal)).ToList());

    public Dictionary<InstanceKey, InstanceOverride> Covers { get; } = [];
    public Task<List<InstanceOverride>> Overrides(string ns, ServiceKey? service = null) =>
        Task.FromResult(Covers.Values.Where(item => item.Key.Service.NamespaceId == ns &&
            (service is null || item.Key.Service == service)).ToList());

    public Task<List<InstanceOverride>> Overrides(IReadOnlyCollection<InstanceKey> keys) =>
        Task.FromResult(keys.Where(Covers.ContainsKey).Select(key => Covers[key]).ToList());

    public Task SaveOverride(InstanceOverride item)
    {
        Covers[item.Key] = item;
        return Task.CompletedTask;
    }

    public Task RemoveOverrides(IReadOnlyCollection<InstanceKey> keys)
    {
        foreach (var key in keys) Covers.Remove(key);
        return Task.CompletedTask;
    }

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

    /// <summary>被其他事务占用的实例。成批续约应跳过它们。</summary>
    public HashSet<InstanceKey> Busy { get; } = [];

    public Task<List<Instance>> LockInstances(IReadOnlyCollection<InstanceKey> keys) =>
        Task.FromResult(keys.Where(Instances.ContainsKey).Select(key => Instances[key]).ToList());

    public Task<List<Instance>> LockFreeInstances(IReadOnlyCollection<InstanceKey> keys) =>
        LockInstances([.. keys.Except(Busy)]);

    // 数据库的插入语句遇到重复的键会失败，替身保持一致。
    public Task AddInstances(IReadOnlyCollection<Instance> hosts)
    {
        foreach (var host in hosts) Instances.Add(host.Identity(), host);
        return Task.CompletedTask;
    }

    /// <summary>实例正在使用的连接。</summary>
    public Dictionary<InstanceKey, string> Connections { get; } = [];

    public Task<Dictionary<InstanceKey, string>> InstanceConnections(IReadOnlyCollection<InstanceKey> keys) =>
        Task.FromResult(Connections.Where(item => keys.Contains(item.Key)).ToDictionary());

    public Task RenewInstances(IReadOnlyCollection<InstanceKey> keys, string? connection = null)
    {
        foreach (var key in keys) if (connection is not null) Connections[key] = connection;
        foreach (var key in keys)
            Instances[key] = Instances[key] with { LastBeat = Math.Max(Instances[key].LastBeat, Now), Healthy = true };
        return Task.CompletedTask;
    }

    public Task RemoveInstances(IReadOnlyCollection<InstanceKey> keys)
    {
        foreach (var key in keys) Instances.Remove(key);
        return Task.CompletedTask;
    }

    public Task Audit(string ns, IReadOnlyCollection<AuditItem> items) =>
        Task.WhenAll(items.Select(item => Audit(ns, item.Action, item.Target, item.Actor)));

    public Task<ConfigVersion?> Config(ConfigKey key) => Task.FromResult(Versions.GetValueOrDefault(key));
    public Task<List<ConfigVersion>> Configs(ConfigKey[] keys) => keys.Any(Damaged.Contains)
        ? throw new InvalidDataException("正文无法解密。")
        : Task.FromResult(keys.Where(Versions.ContainsKey).Select(key => Versions[key]).ToList());
    public Task<List<string>> ConfigNamespaces() => Task.FromResult(Versions.Keys.Select(key => key.NamespaceId).Distinct().ToList());
    public bool IsUnavailable(Exception error) => false;
    public Task<Dictionary<ConfigKey, long>> RevisionsByPrefix(string ns, string group, string prefix) =>
        Task.FromResult(Versions.Where(v => v.Key.NamespaceId == ns && v.Key.Group == group &&
            v.Key.Name.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(v => v.Key, v => v.Value.Revision));

    public Task<Dictionary<ConfigKey, long>> Revisions(ConfigKey[] keys) =>
        Task.FromResult(keys.Where(Versions.ContainsKey).ToDictionary(k => k, k => Versions[k].Revision));

    public async Task<ConfigState> ConfigState(string ns, ConfigKey[] keys) => new(await Configs(keys),
        (await Releases.Canaries(keys)).Select(canary => canary.Key).ToHashSet(), await Quota(ns));

    /// <summary>模拟发布后在同一事务内读回新版本。真实自增和历史裁剪由数据库测试验证。</summary>
    public Task<List<ConfigVersion>> Append(IReadOnlyCollection<Change> changes, int historyLimit)
    {
        Appends++;
        foreach (var change in changes)
        {
            Changes.Add(change);
            var key = change.Key;
            if (change.Content is null) Versions.Remove(key);
            else Versions[key] = new(key.NamespaceId, key.Group, key.Name, change.Format, change.Content,
                Versions.Values.Select(v => v.Revision).DefaultIfEmpty(0).Max() + 1, Now);
        }
        return Task.FromResult(changes.Where(change => change.Content is not null).Select(change => Versions[change.Key]).ToList());
    }

    /// <summary>成批写入配置的次数。</summary>
    public int Appends { get; private set; }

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

    public Task<Dictionary<string, ChangeMark>> LastChanges(string[] namespaces) =>
        Task.FromResult(AuditLog.Where(e => namespaces.Contains(e.NamespaceId)).GroupBy(e => e.NamespaceId)
            .ToDictionary(g => g.Key, g => Mark(g.MaxBy(e => e.Id)!)));

    public Task<Dictionary<string, List<CommittedChange>?>> ChangesSince(IReadOnlyDictionary<string, ChangeMark> marks) =>
        Task.FromResult(marks.ToDictionary(item => item.Key, item =>
        {
            var events = AuditLog.Where(e => e.NamespaceId == item.Key).ToArray();
            return item.Value.Time == 0 || events.Any(e => Mark(e) == item.Value)
                ? events.Where(e => e.Id > item.Value.Id).Select(e => new CommittedChange(e.NamespaceId, e.Action, e.Target, e.CreatedAt, e.Actor)).ToList() : null;
        }));

    public Task<Dictionary<string, long>> ChangeTimes(string ns, long after, long since) =>
        Task.FromResult(AuditLog.Where(e => e.NamespaceId == ns && e.Id > after && e.CreatedAt > since)
            .GroupBy(e => e.Target).ToDictionary(g => g.Key, g => g.Max(e => e.CreatedAt)));

    private static ChangeMark Mark(AuditEntry entry) => new(entry.Id, entry.CreatedAt);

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

    public Task<List<RuntimeRecord>> RuntimeRecords(string? nodeId = null) => Task.FromResult(RuntimeSettings.Values
        .Where(record => nodeId is null || record.NodeId == nodeId || record.NodeId == RuntimeRecord.Cluster).ToList());

    public Task SaveRuntimeRecord(RuntimeRecord record)
    {
        RuntimeSettings[record.NodeId] = record;
        return Task.CompletedTask;
    }

    public Task DropNode(string nodeId)
    {
        Members.Remove(nodeId);
        RuntimeSettings.Remove(nodeId);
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
