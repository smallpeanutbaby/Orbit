using Orbit.Application.Clusters;
using Orbit.Application.Configuration;
using Orbit.Application.Operations;

namespace Orbit.Http.Management;

/// <summary>将入口节点的运行信号和目标集群的治理操作分开。切换目标集群不会改变入口身份。</summary>
internal static class OperationsEndpoints
{
    internal static void MapOperations(this RouteGroupBuilder api)
    {
        api.MapGet("/identity", (Deployment server, ReleasePolicy policy) =>
            Results.Ok(new { server.ClusterId, server.NodeId, server.Version, policy.RequireApproval })).WithMetadata(new OutageOperation(), TrafficClass.Exempt);
        api.MapGet("/consensus", Consensus).WithMetadata(new AdminOnly());
        api.MapDelete("/nodes", Retire).WithMetadata(new AdminOnly());
        api.MapPost("/nodes/drain", Drain).WithMetadata(new AdminOnly());
        api.MapPost("/nodes/balance", Balance).WithMetadata(new AdminOnly());
        api.MapGet("/audit", Audit).WithMetadata(new AdminOnly());
        api.MapGet("/alerts", (RuntimeMetrics metrics, Deployment server, NodeWorker worker) => Results.Ok(new
        {
            server.NodeId, worker.Ready,
            items = metrics.Alerts.Select(a => new { a.Key, message = a.Value })
        })).WithMetadata(new AdminOnly());
    }

    private static async Task<IResult> Retire(HttpRequest request, ClusterManager manager, CancellationToken ct)
    {
        var node = ServerOptions.CheckId(request.Field("nodeId") ?? "");
        await manager.Retire(request.Scope(), node, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Drain(HttpRequest request, ClusterManager manager, CancellationToken ct)
    {
        var body = await request.Body<DrainRequest>();
        await manager.Drain(request.Scope(), ServerOptions.CheckId(body.NodeId ?? ""),
            body.Draining ?? throw Fault.Invalid("需要 draining。"), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Balance(HttpRequest request, ClusterManager manager, CancellationToken ct) =>
        Results.Ok(new { items = await manager.Balance(request.Scope(), ct) });

    // 多取一行以判断是否还有下一页，游标指向最后一条已返回的事件。
    private static async Task<IResult> Audit(HttpRequest request, IOrbitStore store, CancellationToken ct)
    {
        var size = request.PageField("pageSize", 50, 200);
        var ns = ApiInput.Namespace(request.Field("namespaceId"));
        long? before = null;
        if (request.Field("before") is { } text)
            before = long.TryParse(text, out var id) && id > 0 ? id : throw Fault.Invalid("before 必须为正整数。");
        var rows = await store.Read(request.Scope().ClusterId, db => db.AuditPage(ns, before, size + 1), ct);
        return Results.Ok(new { items = rows.Take(size), nextBefore = rows.Count > size ? (long?)rows[size - 1].Id : null });
    }

    private static async Task<IResult> Consensus(HttpRequest request, Deployment server, IOrbitStore store,
        IWriteConsensus consensus, CancellationToken ct)
    {
        var cluster = request.Scope().ClusterId;
        var fence = await store.Read(cluster, db => db.Fence(), ct);
        return Results.Ok(await consensus.Status(cluster, server.NodeId, fence, ct));
    }
}
