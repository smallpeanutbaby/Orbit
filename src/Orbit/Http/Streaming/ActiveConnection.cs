using System.Data.Common;
using Orbit.Application.Operations;
using Orbit.Application.Streaming;
using Orbit.Domain.Streaming;

namespace Orbit.Http.Streaming;

/// <summary>把订阅目录的租约绑定到 HTTP 请求。即便请求已取消也尝试清理，失败时由数据库过期机制兜底。</summary>
internal sealed class ActiveConnection(Subscriptions subscriptions, StreamLease lease, PushMetrics metrics, ILogger logger) : IAsyncDisposable
{
    internal static async Task<ActiveConnection> Open(HttpRequest request, Subscriptions subscriptions,
        StreamClient client, string protocol, IEnumerable<StreamTarget> targets, CancellationToken ct,
        IReadOnlyDictionary<StreamTarget, long>? held = null)
    {
        var services = request.HttpContext.RequestServices;
        var lease = await subscriptions.Open(request.Scope(), client, protocol, targets, ct, held);
        var metrics = services.GetRequiredService<RuntimeMetrics>().Push(lease.Targets[0].Kind);
        metrics.Open();
        return new(subscriptions, lease, metrics, services.GetRequiredService<ILogger<ActiveConnection>>());
    }

    /// <summary>用于成批续约的目录租约。</summary>
    internal StreamLease Lease => lease;

    /// <summary>清理使用独立超时，不能把一次断开的订阅读成持续活动的会话。</summary>
    public async ValueTask DisposeAsync()
    {
        metrics.Close();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await subscriptions.Close(lease, deadline.Token); }
        catch (Exception ex) when (ex is DbException or EndOfStreamException or OperationCanceledException or TimeoutException)
        {
            logger.LogWarning("订阅目录清理失败，记录将按租约过期，原因 {Reason}", ex.GetType().Name);
        }
    }
}
