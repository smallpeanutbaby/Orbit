namespace Orbit.UnitTests.Application;

// 每个用例独立持有一个会话，直接推进时钟。写入记录用于断言业务层发出的命令。
internal sealed class TestStore : IOrbitStore, IWriteSession
{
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

    public Task<T> Read<T>(string cluster, Func<IReadSession, Task<T>> query, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Cluster = cluster;
        return query(this);
    }

    public Task<T> Write<T>(string cluster, string? guard, Func<IWriteSession, Task<T>> command,
        CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Cluster = cluster;
        Guard = guard;
        return command(this);
    }

    public Task<Instance?> Host(InstanceKey key) => Task.FromResult(Instances.GetValueOrDefault(key));
    public Task<List<Instance>> Hosts(string ns, ServiceKey? service = null) =>
        Task.FromResult(Instances.Values.Where(h => h.NamespaceId == ns &&
            (service is null || h.Identity().Service == service)).ToList());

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
    public Task<List<ConfigVersion>> Configs(string ns) =>
        Task.FromResult(Versions.Values.Where(v => v.NamespaceId == ns).ToList());
    public Task<Dictionary<ConfigKey, string>> Digests(ConfigKey[] keys) =>
        Task.FromResult(keys.Where(Versions.ContainsKey).ToDictionary(k => k, k => Versions[k].Md5));

    public Task Append(Change change, int historyLimit)
    {
        Changes.Add(change);
        return Task.CompletedTask;
    }

    public Task<List<ConfigVersion>> History(ConfigKey key) =>
        Task.FromResult<List<ConfigVersion>>(Versions.TryGetValue(key, out var row) ? [row] : []);

    public Task<List<Space>> Spaces() => Task.FromResult(Namespaces.Values.ToList());
    public Task<bool> ContainsData(string ns) => Task.FromResult(
        Instances.Keys.Any(k => k.Service.NamespaceId == ns) || Versions.Keys.Any(k => k.NamespaceId == ns));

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

    public Task ReleaseNode(string nodeId, string sessionId)
    {
        if (Members.TryGetValue(nodeId, out var member) && member.SessionId == sessionId)
            Members.Remove(nodeId);
        return Task.CompletedTask;
    }

    public Task Sweep(bool resetEphemeral)
    {
        Sweeps.Add(resetEphemeral);
        return Task.CompletedTask;
    }
}
