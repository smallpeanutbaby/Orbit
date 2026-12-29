using Orbit.Application.Clusters;

namespace Orbit.Hosting;

/// <summary>负载均衡器使用短时就绪检查。失败仅返回状态，避免暴露集群和数据库详情。</summary>
internal static class Readiness
{
    internal static async Task<IResult> Check(NodeWorker worker, ClusterManager manager, CancellationToken ct)
    {
        if (!worker.Ready) return Results.StatusCode(503);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await manager.OwnsLease(deadline.Token).WaitAsync(deadline.Token) && worker.Ready
                ? Results.Json(new { status = "UP", application = "Orbit" }) : Results.StatusCode(503);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.StatusCode(503); }
    }
}
