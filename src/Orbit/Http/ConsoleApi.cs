namespace Orbit.Http;

public static class ConsoleApi
{
    public static void MapConsole(this WebApplication app, Deployment server, Access access)
    {
        app.MapGet("/api/overview", async (HttpRequest r, ConsoleService console, CancellationToken ct) =>
        {
            var ns = (await Inputs.Read(r)).NamespaceId;
            var scope = r.Scope();
            var s = await console.Overview(scope, ns, ct);
            return Results.Json(new
            {
                scope.ClusterId, server.NodeId, server.Provider, server.Version, s.Nodes,
                namespaceId = ns, namespaces = s.Spaces.Select(x => x.NamespaceId),
                namespaceDetails = s.Spaces, s.Instances, s.Configs, s.Events,
                role = scope.Actor, username = scope.Actor, authEnabled = access.Enabled
            });
        });
        app.MapGet("/api/history", async (HttpRequest r, ConfigurationCenter center, CancellationToken ct) =>
            Results.Json(await center.History(r.Scope(), (await Inputs.Read(r)).Config(), ct)));
        app.MapGet("/api/clusters", async (HttpRequest r, ClusterManager manager, CancellationToken ct) =>
            Results.Json(await manager.Clusters(access.Enabled && r.Scope().Actor == "admin", ct)));
        app.MapMethods("/api/namespaces", ["POST", "DELETE"], async (HttpRequest r, ConsoleService console, CancellationToken ct) =>
        {
            var p = await Inputs.Read(r);
            var space = new Space(Inputs.Name(p.Get("namespaceId"), "namespaceId"), p.Get("description")?.Trim() ?? "");
            await console.SetSpace(r.Scope(), space, HttpMethods.IsDelete(r.Method), ct);
            return Results.Text("true");
        }).WithMetadata(new AdminOnly());
    }
}
