using Orbit.Application.Clusters;
using Orbit.Application.Runtime;

namespace Orbit.Http.Management;

/// <summary>不重启节点修改日志级别、流量上限和部分功能的开关。</summary>
internal static class RuntimeEndpoints
{
    internal static void MapRuntime(this RouteGroupBuilder api)
    {
        // 流量上限设置得过低时，管理员仍然要能改回来。
        api.MapGet("/runtime-settings", Get).WithMetadata(new AdminOnly(), TrafficClass.Exempt);
        api.MapPut("/runtime-settings", Save).WithMetadata(new AdminOnly(), TrafficClass.Exempt);
        api.MapDelete("/runtime-settings", Reset).WithMetadata(new AdminOnly(), TrafficClass.Exempt);
    }

    private static async Task<IResult> Get(HttpRequest request, RuntimeControl control, ServerOptions settings, Deployment server,
        ProbeTarget[] probes, CancellationToken ct)
    {
        var overview = await control.Get(request.Scope(), ct);
        return Results.Ok(new
        {
            cluster = overview.Cluster is { } record ? RuntimeRecordView.From(record) : null,
            nodes = overview.Nodes.Select(node => new
            {
                node.NodeId, node.Online, node.Applied, settings = node.Record is { } own ? RuntimeRecordView.From(own) : null
            }),
            // 各节点的启动设置可能不同，这里只说明正在响应的节点。
            startup = new
            {
                server.NodeId, settings.Limits, disconnectGraceMs = (int)settings.DisconnectGrace.TotalMilliseconds,
                healthChecks = probes.Length > 0, readCache = settings.Cache.Enabled
            }
        });
    }

    private static async Task<IResult> Save(HttpRequest request, RuntimeControl control, CancellationToken ct)
    {
        var body = await request.Body<RuntimeRequest>();
        var record = await control.Save(request.Scope(), Node(body.NodeId), body.ToSettings(), body.LogMinutes, ct);
        return Results.Ok(RuntimeRecordView.From(record));
    }

    private static async Task<IResult> Reset(HttpRequest request, RuntimeControl control, CancellationToken ct)
    {
        await control.Reset(request.Scope(), Node(request.Field("nodeId")), ct);
        return Results.NoContent();
    }

    private static string? Node(string? id) => id is null ? null : ServerOptions.CheckId(id);
}
