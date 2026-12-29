namespace Orbit.Application.Abstractions;

// 一次调用绑定一个服务端集群和一个数据库事务。回调内的仓储共享相同快照和时钟。
public interface IOrbitStore
{
    Task<T> Read<T>(string cluster, Func<IReadSession, Task<T>> query, CancellationToken cancel);
    // guard 非空时，在读写前取得命名空间级写锁。心跳只需锁对应实例。
    Task<T> Write<T>(string cluster, string? guard, Func<IWriteSession, Task<T>> command, CancellationToken cancel);
}

public interface IReadSession : IInstanceQueries, IConfigQueries, IOperationsQueries
{
    long Now { get; }
    LeasePolicy Lease { get; }
}

public interface IWriteSession : IReadSession
{
    Task SaveInstance(Instance host);
    Task RemoveInstance(InstanceKey key);
    Task Append(Change change, int historyLimit);
    Task PutSpace(Space space);
    Task DropSpace(string ns);
    Task Audit(string ns, string action, string target, string actor);
    Task SaveNode(Member node);
    Task ReleaseNode(string nodeId, string sessionId);
    Task Sweep(bool resetEphemeral);
}

public interface IInstanceQueries
{
    Task<Instance?> Host(InstanceKey key);
    Task<List<Instance>> Hosts(string ns, ServiceKey? service = null);
}

public interface IConfigQueries
{
    Task<ConfigVersion?> Config(ConfigKey key);
    Task<List<ConfigVersion>> Configs(string ns);
    Task<List<ConfigVersion>> History(ConfigKey key);
    Task<Dictionary<ConfigKey, string>> Digests(ConfigKey[] keys);
}

public interface IOperationsQueries
{
    Task<List<Member>> Nodes(bool allClusters = false);
    Task<List<Space>> Spaces();
    Task<List<AuditEntry>> Events(string ns);
    Task<bool> ContainsData(string ns);
}

public readonly record struct UserScope(string ClusterId, string Actor);
