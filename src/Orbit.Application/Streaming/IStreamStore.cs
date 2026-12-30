namespace Orbit.Application.Streaming;

/// <summary>短期订阅目录独立于业务写事务，不随快照恢复。所有存活边界以数据库时钟为准。</summary>
public interface IStreamStore
{
    /// <summary>原子登记已经全部授权的监听项。</summary>
    Task Register(StreamLease lease, CancellationToken ct);

    /// <summary>续约活动连接。若租约已被清理则关闭连接，让客户端重新登记。</summary>
    Task<bool> Renew(StreamLease lease, CancellationToken ct);

    /// <summary>关闭连接时移除该连接的全部目标。</summary>
    Task Remove(StreamLease lease, CancellationToken ct);

    /// <summary>分页查询未过期的订阅者和监听者。</summary>
    Task<SubscriptionPage> List(string cluster, SubscriptionFilter filter, CancellationToken ct);
}
