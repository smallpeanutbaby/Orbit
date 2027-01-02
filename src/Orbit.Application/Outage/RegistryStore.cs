using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;

namespace Orbit.Application.Outage;

/// <summary>注册、续约和查询实例时使用的存储。数据库中断时改用内存中的登记，其他服务端集群始终访问数据库。</summary>
public sealed class RegistryStore(IOrbitStore store, RegistryOutage outage, Deployment server) : IOrbitStore
{
    /// <inheritdoc />
    public bool IsUnavailable(Exception error) => store.IsUnavailable(error);

    /// <inheritdoc />
    public Task<T> Read<T>(string cluster, Func<IReadSession, Task<T>> query, CancellationToken cancel) =>
        cluster != server.ClusterId ? store.Read(cluster, query, cancel)
            : outage.Run(token => store.Read(cluster, query, token), query, cancel);

    /// <inheritdoc />
    public Task<T> Write<T>(string cluster, string? guard, Func<IWriteSession, Task<T>> command, CancellationToken cancel,
        WriteTargets? targets = null) =>
        cluster != server.ClusterId ? store.Write(cluster, guard, command, cancel, targets)
            : outage.Run(token => store.Write(cluster, guard, command, token, targets), command, cancel);
}
