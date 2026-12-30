using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>管理长连接和长轮询在订阅目录中的临时租约。变更本身由 <see cref="ChangeFeed"/> 提供。</summary>
public sealed class Subscriptions(IStreamStore directory, Deployment server)
{
    /// <summary>为 SSE 或批量长轮询登记临时租约。重复的查询项只计一次。</summary>
    public async Task<StreamLease> Open(UserScope scope, StreamClient client, string protocol,
        IEnumerable<StreamTarget> targets, CancellationToken ct)
    {
        var lease = new StreamLease(Guid.NewGuid().ToString("N"), scope, server.NodeId, protocol, client,
            targets.Distinct().ToArray());
        await directory.Register(lease, ct);
        return lease;
    }

    /// <summary>正常结束后主动释放目录记录，进程崩溃则由超时清理。</summary>
    public Task Close(StreamLease lease, CancellationToken ct) => directory.Remove(lease, ct);

    /// <summary>管理端查询活动连接，跨节点合并由目录负责。</summary>
    public Task<SubscriptionPage> List(UserScope scope, SubscriptionFilter filter, CancellationToken ct) =>
        directory.List(scope.ClusterId, filter, ct);
}
