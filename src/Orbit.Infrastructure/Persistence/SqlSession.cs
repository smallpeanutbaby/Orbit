using Orbit.Application.Naming;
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
    private readonly ConfigRepository _configs;
    private readonly QuotaRepository _quotas;
    private readonly NodeRepository _nodes;
    private readonly NamespaceRepository _spaces;
    private readonly AuditRepository _audit;

    /// <inheritdoc />
    public long Now { get; }

    /// <inheritdoc />
    public LeasePolicy Lease { get; }

    /// <summary>最后心跳等于此时刻的临时实例也已过期，列表、删除检查和清理使用同一边界。</summary>
    private long ExpiryCutoff => Now - Lease.ExpireAfterMs;

    /// <summary>把仓储绑定至同一个事务上下文，防止在同一次操作中使用不同连接或时钟。</summary>
    private SqlSession(SqlSessionContext context, NodeRepository nodes, string source, long now, LeasePolicy lease)
    {
        _context = context;
        Now = now;
        Lease = lease;
        _instances = new(context);
        _services = new(context);
        _configs = new(context);
        _quotas = new(context);
        ReleaseCommands = new ReleaseRepository(context);
        ApplicationCommands = new ApplicationRepository(context);
        _nodes = nodes;
        _spaces = new(context);
        _audit = new(context, source);
    }

    /// <summary>在已取得必要锁的事务中读取一次时钟。跨集群请求使用目标集群的租约，审计记录入口节点。</summary>
    public static async Task<SqlSession> Open(SqlSessionContext context, Deployment server)
    {
        var now = await context.Scalar<long>(context.Dialect.Clock);
        var nodes = new NodeRepository(context);
        var lease = context.Cluster == server.ClusterId && !context.ClusterLocked
            ? server.Lease : await nodes.ReadLease();
        return new SqlSession(context, nodes, server.NodeId, now, lease);
    }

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
    public Task<Instance?> Host(InstanceKey key) => _instances.Find(key);

    /// <inheritdoc />
    public Task<List<Instance>> Hosts(string ns, ServiceKey? service = null) => _instances.List(ns, service);

    /// <inheritdoc />
    public Task<List<Instance>> Hosts(string ns, string group, string[] services) => _instances.List(ns, group, services);

    /// <inheritdoc />
    public Task SaveInstance(Instance host) => _instances.Save(host);

    /// <inheritdoc />
    public Task RemoveInstance(InstanceKey key) => _instances.Remove(key);

    /// <inheritdoc />
    public Task<ConfigVersion?> Config(ConfigKey key) => _configs.Current(key);

    /// <inheritdoc />
    public Task<List<ConfigVersion>> Configs(ConfigKey[] keys) => _configs.Current(keys);

    /// <inheritdoc />
    public Task<List<string>> ConfigNamespaces() => _configs.Namespaces();

    /// <inheritdoc />
    public Task<List<ConfigVersion>> History(ConfigKey key) => _configs.History(key);

    /// <inheritdoc />
    public Task<Dictionary<ConfigKey, long>> Revisions(ConfigKey[] keys) => _configs.Revisions(keys);

    /// <inheritdoc />
    public Task Append(Change change, int historyLimit) => _configs.Append(change, Now, historyLimit);

    /// <inheritdoc />
    public Task<List<Member>> Nodes(bool allClusters = false) => _nodes.List(allClusters);

    /// <inheritdoc />
    public Task SaveNode(Member node) => _nodes.Save(node);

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
    public Task Audit(string ns, string action, string target, string actor) =>
        _audit.Append(ns, action, target, actor, Now);

    /// <inheritdoc />
    public Task<List<AuditEntry>> Events(string ns) => _audit.Recent(ns);

    /// <inheritdoc />
    public Task<Dictionary<string, long>> ChangeCursors(string[] namespaces) => _audit.Latest(namespaces);

    /// <summary>单机重启时清除所有临时实例，集群节点只清除过期实例。审计保留 30 天。</summary>
    public async Task Sweep(bool resetEphemeral)
    {
        await _instances.RemoveExpired(resetEphemeral ? long.MaxValue : ExpiryCutoff);
        await _audit.RemoveBefore(Now - 30L * 86400000);
    }

    /// <inheritdoc />
    public Task<Member?> Node(string nodeId) => _nodes.Find(nodeId);

    /// <inheritdoc />
    public Task DropNode(string nodeId) => _nodes.Drop(nodeId);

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
