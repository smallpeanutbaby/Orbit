using Orbit.Application.Clusters;
using Orbit.Application.Outage;

namespace Orbit.Hosting;

/// <summary>负载均衡器使用短时就绪检查。失败仅返回状态，避免暴露集群和数据库详情。</summary>
internal static class Readiness
{
    /// <summary>进程存活检查。数据库中断时重启节点会丢失内存副本，因此不能用就绪检查决定是否重启。</summary>
    internal static IResult Live() => Status("UP");

    private static IResult Status(string status) => Results.Json(new { status, application = "Orbit" });

    /// <summary>能否读取配置。数据库中断但内存副本仍然有效时，节点还可以接收读取配置的请求。</summary>
    internal static async Task<IResult> CheckReads(NodeWorker worker, ClusterManager manager, OutageMirror mirror, CancellationToken ct) =>
        !mirror.IsAvailable ? await Check(worker, manager, ct) : Status(mirror.IsDown ? "DEGRADED" : "UP");

    internal static async Task<IResult> Check(NodeWorker worker, ClusterManager manager, CancellationToken ct)
    {
        if (!worker.Ready) return Results.StatusCode(503);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await manager.OwnsLease(deadline.Token).WaitAsync(deadline.Token) && worker.Ready
                ? Live() : Results.StatusCode(503);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.StatusCode(503); }
    }
}
