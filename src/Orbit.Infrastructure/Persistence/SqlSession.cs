using Orbit.Application.Naming;
using Orbit.Application.Runtime;
using Orbit.Application.Applications;
using Orbit.Infrastructure.Applications;
using Orbit.Application.Configuration;
using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Domain.Auditing;
using Orbit.Domain.Clusters;
using Orbit.Domain.Configuration;
using Orbit.Domain.Namespaces;
using Orbit.Domain.Naming;

namespace Orbit.Infrastructure.Persistence;

/// <summary>
/// 将一次读写涉及的仓储组合为应用层会话。会话统一决定数据库时间、过期边界和审计来源，
/// 各仓储只处理对应的表。所有调用须在存储回调内依次完成。
/// </summary>
internal sealed class SqlSession : IWriteSession
{
    /// <inheritdoc />
    public IReleaseQueries Releases => ReleaseCommands;

    /// <inheritdoc />
    public IReleaseStore ReleaseCommands { get; }

    /// <inheritdoc />
    public IApplicationQueries Applications => ApplicationCommands;

    /// <inheritdoc />
    public IApplicationStore ApplicationCommands { get; }

    /// <inheritdoc />
    public Task<List<ConfigMetadata>> ConfigMetadata(string ns) => _configs.Metadata(ns);

    /// <inheritdoc />
    public Task<ConfigPage> FindConfigs(ConfigFilter filter) => _configs.Search(filter);

    /// <inheritdoc />
    public Task<ExportPage> ExportConfigs(ConfigFilter filter) => _configs.Export(filter);

    private readonly SqlSessionContext _context;
    private readonly InstanceRepository _instances;
    private readonly ServiceRepository _services;
    private readonly OverrideRepository _overrides;
    private readonly ConfigRepository _configs;
    private readonly DescriptionRepository _descriptions;
    private readonly QuotaRepository _quotas;
    private readonly NodeRepository _nodes;
    private readonly NamespaceRepository _spaces;
    private readonly AuditRepository _audit;
    private readonly RuntimeRepository _runtime;

    /// <inheritdoc />
    public long Now { get; }

    /// <inheritdoc />
    public LeasePolicy Lease { get; }

    // 整个集群刚经历过无法写入的中断时有值。最后心跳晚于此时刻的临时实例在中断前是健康的。
    private readonly long? _healthySince;

    /// <summary>最后心跳等于此时刻的临时实例也已过期，列表、删除检查和清理使用同一边界。</summary>
    private long ExpiryCutoff => Math.Min(Now - Lease.ExpireAfterMs, _healthySince ?? long.MaxValue);

    private readonly List<CommittedChange> _changes = [];

    /// <summary>本次事务写入审计的变更，提交后用来通知本机。</summary>
    internal IReadOnlyList<CommittedChange> Changes => _changes;

    /// <summary>本次会话更新过节点心跳。</summary>
    internal bool NodeSaved { get; private set; }

    /// <summary>把仓储绑定至同一个事务上下文，防止在同一次操作中使用不同连接或时钟。</summary>
    private SqlSession(SqlSessionContext context, NodeRepository nodes, string source, long now, LeasePolicy lease,
        long? healthySince)
    {
        _context = context;
        Now = now;
        Lease = lease;
        _healthySince = healthySince;
        _instances = new(context);
        _services = new(context);
        _overrides = new(context);
        _configs = new(context);
        _descriptions = new(context);
        _quotas = new(context);
        ReleaseCommands = new ReleaseRepository(context);
        ApplicationCommands = new ApplicationRepository(context);
        _nodes = nodes;
        _spaces = new(context);
        _audit = new(context, source);
        _runtime = new(context);
    }

    /// <summary>为一次事务建立会话。跨集群请求使用目标集群的租约，审计记录入口节点。</summary>
    /// <param name="context">本次事务。</param>
    /// <param name="server">入口节点的部署信息。</param>
    /// <param name="now">取得必要的锁之后读取的数据库时间。</param>
    /// <param name="overdue">判断本节点是否已经连续几轮没有续约成功，需要确认集群是否中断过。</param>
    public static async Task<SqlSession> Open(SqlSessionContext context, Deployment server, long now, Func<bool> overdue)
    {
        var nodes = new NodeRepository(context);
        var lease = context.Cluster == server.ClusterId && !context.ClusterLocked
            ? server.Lease : await nodes.ReadLease();
        // 数据库可能在返回时间之前停止响应，等待期间也算中断，所以取得时间后再判断。
        // 其他节点仍在续约时，应用可以改用它们，租约照常计时。
        long? healthySince = overdue() && await nodes.LastSeen() is > 0 and var seen && now - seen >= server.OutageAfterMs
            ? seen - lease.UnhealthyAfterMs : null;
        return new SqlSession(context, nodes, server.NodeId, now, lease, healthySince);
    }

    // 中断期间应用无法续约，这段时间不计入租约。恢复后给应用一个完整的租约时间重新续约。
    private Instance Resume(Instance host) => host.Ephemeral && host.LastBeat > _healthySince
        ? host with { LastBeat = Math.Max(host.LastBeat, Now) } : host;

    /// <inheritdoc />
    public Task<ServicePage> Services(ServiceFilter filter) => _instances.Services(filter, ExpiryCutoff);

    /// <inheritdoc />
    public Task<List<ServiceSettings>> ServiceSettings(string ns, string? group = null, string[]? services = null) =>
        _services.List(ns, group, services);

    /// <inheritdoc />
    public Task SaveServiceSettings(ServiceSettings settings) => _services.Save(settings);

    /// <inheritdoc />
    public Task<bool> RemoveServiceSettings(ServiceKey service) => _services.Remove(service);

    /// <inheritdoc />
    public Task<List<InstanceOverride>> Overrides(string ns, ServiceKey? service = null) => _overrides.List(ns, service);

    /// <inheritdoc />
    public Task<List<InstanceOverride>> Overrides(IReadOnlyCollection<InstanceKey> keys) =>
        _instances.TakeOverrides(keys) is { } rows ? Task.FromResult(rows) : _overrides.List(keys);

    /// <inheritdoc />
    public Task SaveOverride(InstanceOverride item) => _overrides.Save(item);

    /// <inheritdoc />
    public Task RemoveOverrides(IReadOnlyCollection<InstanceKey> keys) => _overrides.Remove(keys);

    /// <inheritdoc />
    public async Task<Instance?> Host(InstanceKey key) => await _instances.Find(key) is { } host ? Resume(host) : null;

    /// <inheritdoc />
    public Task<List<ServiceKey>> ServiceNames(string ns) => _instances.Names(ns);
    public Task<List<string>> InstanceNamespaces() => _instances.Namespaces();

    /// <inheritdoc />
    public async Task<Dictionary<InstanceKey, long>> SilentInstances() =>
        await _instances.Silent(Now - Lease.UnhealthyAfterMs, _healthySince ?? long.MaxValue);

    /// <inheritdoc />
    public async Task<List<Instance>> Hosts(string ns, ServiceKey? service = null) =>
        (await _instances.List(ns, service)).ConvertAll(Resume);

    /// <inheritdoc />
    public async Task<List<Instance>> Hosts(string ns, string group, string[] services) =>
        (await _instances.List(ns, group, services)).ConvertAll(Resume);

    /// <inheritdoc />
    public async Task<List<Instance>> HostsByPrefix(string ns, string group, string prefix) =>
        (await _instances.ListByPrefix(ns, group, prefix)).ConvertAll(Resume);

    /// <inheritdoc />
    public async Task<List<Instance>> LockInstances(IReadOnlyCollection<InstanceKey> keys) =>
        (await _instances.Lock(keys)).ConvertAll(Resume);

    /// <inheritdoc />
    public async Task<List<Instance>> LockFreeInstances(IReadOnlyCollection<InstanceKey> keys) =>
        (await _instances.Lock(keys, free: true)).ConvertAll(Resume);

    /// <inheritdoc />
    public Task AddInstances(IReadOnlyCollection<Instance> hosts) => _instances.Add(hosts);

    /// <inheritdoc />
    public Task SaveInstance(Instance host) => _instances.Save(host);

    /// <inheritdoc />
    public Task RenewInstances(IReadOnlyCollection<InstanceKey> keys, string? connection = null) => _instances.Renew(keys, Now, connection);

    /// <inheritdoc />
    public Task<Dictionary<InstanceKey, string>> InstanceConnections(IReadOnlyCollection<InstanceKey> keys) => _instances.Connections(keys);

    /// <inheritdoc />
    public Task RemoveInstances(IReadOnlyCollection<InstanceKey> keys) => _instances.Remove(keys);

    /// <inheritdoc />
    public Task<ConfigVersion?> Config(ConfigKey key) => _configs.Current(key);

    /// <inheritdoc />
    public Task<List<ConfigVersion>> Configs(ConfigKey[] keys) => _configs.Current(keys);

    /// <inheritdoc />
    public Task<List<string>> ConfigNamespaces() => _configs.Namespaces();

    /// <inheritdoc />
    public Task<string> ConfigDescription(ConfigKey key) => _descriptions.Find(key);

    /// <inheritdoc />
    public Task SaveConfigDescription(ConfigKey key, string description) => _descriptions.Save(key, description);

    /// <inheritdoc />
    public Task<List<ConfigVersion>> History(ConfigKey key) => _configs.History(key);

    /// <inheritdoc />
    public Task<Dictionary<ConfigKey, long>> Revisions(ConfigKey[] keys) => _configs.Revisions(keys);

    /// <inheritdoc />
    public Task<Dictionary<ConfigKey, long>> RevisionsByPrefix(string ns, string group, string prefix) =>
        _configs.RevisionsByPrefix(ns, group, prefix);

    /// <inheritdoc />
    public Task<ConfigState> ConfigState(string ns, ConfigKey[] keys) => _configs.State(ns, keys);

    /// <inheritdoc />
    public Task<List<ConfigVersion>> Append(IReadOnlyCollection<Change> changes, int historyLimit) =>
        _configs.Append(changes, Now, historyLimit);

    /// <inheritdoc />
    public Task<List<Member>> Nodes(bool allClusters = false) => _nodes.List(allClusters);

    /// <inheritdoc />
    public async Task SaveNode(Member node)
    {
        await _nodes.Save(node);
        NodeSaved = true;
        // 新的节点心跳会抹去中断的痕迹，实例的租约须在同一事务中顺延。
        if (_healthySince is { } since) await _instances.Resume(since, Now);
    }

    /// <inheritdoc />
    public Task ReleaseNode(string nodeId, string sessionId) => _nodes.Release(nodeId, sessionId);

    /// <inheritdoc />
    public Task<List<Space>> Spaces() => _spaces.List(ExpiryCutoff);

    /// <inheritdoc />
    public Task<bool> ContainsData(string ns) => _spaces.ContainsData(ns, ExpiryCutoff);

    /// <inheritdoc />
    public Task PutSpace(Space space) => _spaces.Put(space);

    /// <inheritdoc />
    public async Task DropSpace(string ns)
    {
        await _quotas.Remove(ns);
        await _spaces.Drop(ns);
    }

    /// <inheritdoc />
    public Task Audit(string ns, string action, string target, string actor) => Audit(ns, [new(action, target, actor)]);

    /// <inheritdoc />
    public Task Audit(string ns, IReadOnlyCollection<AuditItem> items)
    {
        _changes.AddRange(items.Select(item => new CommittedChange(ns, item.Action, item.Target, Now, item.Actor)));
        return _audit.Append(ns, items, Now);
    }

    /// <inheritdoc />
    public Task<List<AuditEntry>> Events(string ns) => _audit.Recent(ns);

    /// <inheritdoc />
    public Task<Dictionary<string, long>> ChangeCursors(string[] namespaces) => _audit.Latest(namespaces);

    /// <inheritdoc />
    public Task<Dictionary<string, long>> FirstChanges(string[] namespaces, long after) => _audit.FirstTimes(namespaces, after);

    /// <inheritdoc />
    public Task<Dictionary<string, ChangeMark>> LastChanges(string[] namespaces) => _audit.Last(namespaces);

    /// <inheritdoc />
    public Task<Dictionary<string, List<CommittedChange>?>> ChangesSince(IReadOnlyDictionary<string, ChangeMark> marks) => _audit.Since(marks);

    /// <inheritdoc />
    public Task<Dictionary<string, long>> ChangeTimes(string ns, long after, long since) => _audit.Times(ns, after, since);

    /// <summary>单机重启时清除所有临时实例，集群节点只清除过期实例。审计保留 30 天。</summary>
    public async Task Sweep(bool resetEphemeral)
    {
        await _instances.RemoveExpired(resetEphemeral ? long.MaxValue : ExpiryCutoff);
        await _audit.RemoveBefore(Now - 30L * 86400000);
    }

    /// <inheritdoc />
    public Task<Member?> Node(string nodeId) => _nodes.Find(nodeId);

    /// <inheritdoc />
    public async Task DropNode(string nodeId)
    {
        await _nodes.Drop(nodeId);
        await _runtime.Remove(nodeId);
    }

    /// <inheritdoc />
    public Task<List<RuntimeRecord>> RuntimeRecords(string? nodeId = null) => _runtime.List(nodeId);

    /// <inheritdoc />
    public Task SaveRuntimeRecord(RuntimeRecord record) => _runtime.Save(record);

    /// <inheritdoc />
    public Task<List<AuditEntry>> AuditPage(string ns, long? before, int limit) => _audit.Page(ns, before, limit);

    /// <inheritdoc />
    public Task<ConfigQuota?> Quota(string ns) => _quotas.Find(ns);

    /// <inheritdoc />
    public Task<ConfigQuota> MeasureQuota(string ns) => _quotas.Measure(ns);

    /// <inheritdoc />
    public Task SaveQuota(ConfigQuota quota) => _quotas.Save(quota);

    /// <inheritdoc />
    public Task<WriteFence?> Fence() => Orbit.Infrastructure.Consensus.ConsensusRepository.Read(_context);
}
