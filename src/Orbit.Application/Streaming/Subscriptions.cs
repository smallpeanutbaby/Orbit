using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>管理长连接和长轮询在订阅目录中的临时租约。变更本身由 <see cref="ChangeFeed"/> 提供。</summary>
public sealed class Subscriptions(IStreamStore directory, Deployment server, StreamOutage? outage = null)
{
    // 节点重启后几千条连接同时到达，逐条写入会占满数据库连接，连心跳也要排队。
    private const int BatchSize = 500;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private readonly SharedCalls<StreamLease, bool> _opening = new(async batch =>
    {
        // 数据库中断期间先不登记，恢复后由连接的第一次续约补上。
        if (!await Write(batch, directory.Register, outage)) return false;
        foreach (var lease in batch) lease.Saved();
        return true;
    }, BatchSize);
    private readonly SharedCalls<StreamLease, bool> _closing = new(batch => Write(batch, directory.Remove, outage), BatchSize);

    /// <summary>为 SSE 或批量长轮询登记临时租约。重复的查询项只计一次。</summary>
    /// <param name="scope">集群和访问身份。</param>
    /// <param name="client">客户端自行说明的应用和标识。</param>
    /// <param name="protocol">接入方式。</param>
    /// <param name="targets">监听的全部目标。</param>
    /// <param name="ct">只取消本次等待。</param>
    /// <param name="held">客户端已经拿到的修订号，只用于长轮询。</param>
    public async Task<StreamLease> Open(UserScope scope, StreamClient client, string protocol,
        IEnumerable<StreamTarget> targets, CancellationToken ct, IReadOnlyDictionary<StreamTarget, long>? held = null)
    {
        var lease = new StreamLease(Guid.NewGuid().ToString("N"), scope, server.NodeId, protocol, client,
            targets.Distinct().ToArray()) { Held = held };
        var saved = _opening.Run(lease);
        try
        {
            await saved.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (!saved.IsCompleted)
        {
            // 客户端已经离开，同批的登记仍会提交。提交后随即移除，避免目录中留下不存在的连接。
            _ = saved.ContinueWith(_ => _closing.Run(lease), CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            throw;
        }
        return lease;
    }

    /// <summary>正常结束后主动释放目录记录，进程崩溃则由超时清理。</summary>
    public Task Close(StreamLease lease, CancellationToken ct) => _closing.Run(lease).WaitAsync(ct);

    /// <summary>管理端查询活动连接，跨节点合并由目录负责。</summary>
    public Task<SubscriptionPage> List(UserScope scope, SubscriptionFilter filter, CancellationToken ct) =>
        directory.List(scope.ClusterId, filter, ct);

    private static async Task<bool> Write(IReadOnlyCollection<StreamLease> leases,
        Func<IReadOnlyCollection<StreamLease>, CancellationToken, Task> write, StreamOutage? outage)
    {
        using var limit = new CancellationTokenSource(Limit);
        return await StreamOutage.Run(outage, async token =>
        {
            await write(leases, token);
            return true;
        }, _ => false, limit.Token);
    }
}
