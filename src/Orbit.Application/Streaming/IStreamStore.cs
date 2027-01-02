namespace Orbit.Application.Streaming;

/// <summary>短期订阅目录独立于业务写事务，不随快照恢复。所有存活边界以数据库时钟为准。</summary>
public interface IStreamStore
{
    /// <summary>成批登记已经全部授权的监听项，整批一起成功或失败。</summary>
    Task Register(IReadOnlyCollection<StreamLease> leases, CancellationToken ct);

    /// <summary>成批续约只含一个目标的连接，返回仍然有效的租约。已被清理的连接应关闭，让客户端重新登记。</summary>
    /// <param name="leases">要续约的全部连接。</param>
    /// <param name="revisions">上次续约之后又通知过新修订号的连接，以连接标识为键。</param>
    /// <param name="ct">取消本次写入。</param>
    Task<IReadOnlySet<string>> Renew(IReadOnlyCollection<string> leases, IReadOnlyDictionary<string, long> revisions, CancellationToken ct);

    /// <summary>移除已经关闭的连接及其全部目标。</summary>
    Task Remove(IReadOnlyCollection<StreamLease> leases, CancellationToken ct);

    /// <summary>分页查询未过期的订阅者和监听者。</summary>
    Task<SubscriptionPage> List(string cluster, SubscriptionFilter filter, CancellationToken ct);
}
