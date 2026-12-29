using Orbit.Application.Clusters;
using Orbit.Application.Namespaces;
using Orbit.Application.Operations;
using Orbit.Domain.Namespaces;
using Orbit.Http.Naming;

namespace Orbit.Http.Management;

/// <summary>按角色暴露管理功能。概览返回当前操作集群，以及实际接收请求的入口节点。</summary>
internal static class ManagementEndpoints
{
    internal static void MapManagement(this RouteGroupBuilder api)
    {
        api.MapGet("/overview", Overview);
        api.MapGet("/clusters", Clusters);
        api.MapPut("/namespaces", SaveSpace).WithMetadata(new AdminOnly());
        api.MapDelete("/namespaces", DeleteSpace).WithMetadata(new AdminOnly());
    }

    private static async Task<IResult> Overview(HttpRequest request, ConsoleService console,
        ServerOptions options, CancellationToken ct)
    {
        var ns = ApiInput.Namespace(request.Field("namespaceId"));
        var scope = request.Scope();
        var snapshot = await console.Overview(scope, ns, ct);
        var server = options.Server;
        return Results.Ok(new
        {
            scope.ClusterId, server.NodeId, server.Provider, server.Version, snapshot.Nodes,
            namespaceId = ns, namespaces = snapshot.Spaces.Select(x => x.NamespaceId),
            namespaceDetails = snapshot.Spaces, instances = snapshot.Instances.Select(InstanceView.From),
            snapshot.Configs, snapshot.Events, role = scope.Actor, username = scope.Actor,
            authEnabled = options.Access.Enabled
        });
    }

    private static async Task<IResult> Clusters(HttpRequest request, ClusterManager manager,
        ServerOptions options, CancellationToken ct) =>
        Results.Ok(await manager.Clusters(options.Access.Enabled && request.Scope().Actor == "admin", ct));

    private static async Task<IResult> SaveSpace(HttpRequest request, NamespaceService spaces, CancellationToken ct)
    {
        var body = await request.Body<NamespaceRequest>();
        var space = new Space(ApiInput.Name(body.NamespaceId, "namespaceId"), body.Description?.Trim() ?? "");
        await spaces.SetSpace(request.Scope(), space, false, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteSpace(HttpRequest request, NamespaceService spaces, CancellationToken ct)
    {
        var ns = ApiInput.Name(request.Field("namespaceId"), "namespaceId");
        await spaces.SetSpace(request.Scope(), new(ns, ""), true, ct);
        return Results.NoContent();
    }
}
