using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Naming;
using Orbit.Application.Outage;
using Orbit.Application.Streaming;
using Orbit.Domain.Naming;

namespace Orbit.UnitTests.Support;

/// <summary>共用一个数据库的服务端节点。可以单独断开它与数据库的连接。</summary>
internal sealed class OutageNode : IOrbitStore
{
    private readonly FeedStore _shared;

    internal OutageNode(FeedStore shared, string name, IPeerLink link, TimeProvider clock, LeasePolicy? lease = null, bool joined = true)
    {
        _shared = shared;
        Server = new("alpha", name, "http://" + name, "1", "PostgreSQL", false, lease ?? new(15_000, 30_000), 2000, 10_000);
        Outage = new(this, Server, new(TimeSpan.FromMinutes(30), 1 << 20), link, Signals, clock);
        Joined = joined;
        if (joined) Outage.Join(Session(name));
        Live = new(this, Outage, Server);
        Registry = new(this, null, Live);
    }

    internal static string Session(string name) => "session-" + name;

    internal Deployment Server { get; }
    internal RegistryOutage Outage { get; }
    internal Registry Registry { get; }
    internal RegistryStore Live { get; }
    internal StreamSignal Signals { get; } = new();

    /// <summary>为假表示上次启动的记录还没有到期，正在等待接管。</summary>
    internal bool Joined { get; }

    /// <summary>为真时本节点的读写都失败，其他节点不受影响。</summary>
    internal volatile bool Cut;

    public bool IsUnavailable(Exception error) => error is IOException;

    public Task<T> Read<T>(string cluster, Func<IReadSession, Task<T>> query, CancellationToken cancel) =>
        Cut ? throw new IOException("本节点无法访问数据库") : _shared.Read(cluster, query, cancel);

    public Task<T> Write<T>(string cluster, string? guard, Func<IWriteSession, Task<T>> command, CancellationToken cancel,
        WriteTargets? targets = null) =>
        Cut ? throw new IOException("本节点无法访问数据库") : _shared.Write(cluster, guard, command, cancel, targets);
}
