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
        var permissions = request.Permissions();
        var ns = ApiInput.Namespace(request.Field("namespaceId") ?? permissions.DefaultNamespace);
        request.DemandNamespace(ns);
        var scope = request.Scope();
        var compact = request.Field("compact") switch
        {
            null or "false" => false,
            "true" => true,
            _ => throw Fault.Invalid("compact 只能为 true 或 false。")
        };
        var snapshot = await console.Overview(scope, ns, permissions, ct, compact);
        var server = options.Server;
        return Results.Ok(new
        {
            scope.ClusterId, server.NodeId, server.Provider, server.Version, snapshot.Nodes,
            namespaceId = ns, namespaces = snapshot.Spaces.Select(x => x.NamespaceId),
            namespaceDetails = snapshot.Spaces, instances = snapshot.Instances.Select(InstanceView.From),
            services = snapshot.Services.Select(ServiceSettingsView.From),
            overrides = snapshot.Overrides.Select(OverrideView.From), snapshot.Configs, snapshot.Events, permissions.Role, permissions.Grants, username = scope.Actor,
            authEnabled = options.Access.Enabled
        });
    }

    private static async Task<IResult> Clusters(HttpRequest request, ClusterManager manager,
        ServerOptions options, CancellationToken ct) =>
        Results.Ok(await manager.Clusters(options.Access.Enabled && request.Permissions().Role == "admin", ct));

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
