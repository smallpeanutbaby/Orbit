using Orbit.Application.Naming;

namespace Orbit.Http.Naming;

/// <summary>按服务查找实例或分页列出命名空间内的服务。可用区过滤独立于服务端集群。</summary>
internal static class ServiceEndpoints
{
    internal static void MapServices(this RouteGroupBuilder api)
    {
        api.MapGet("/services", List);
        api.MapGet("/services/instances", Discover);
    }

    private static async Task<IResult> Discover(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var key = InstanceAddress.ForService(request.Field("namespaceId"), request.Field("group"), request.Field("service"));
        var zones = (request.Field("zones") ?? "").Split(',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (!bool.TryParse(request.Field("availableOnly") ?? "false", out var available))
            throw Fault.Invalid("availableOnly 只能为 true 或 false。");
        var hosts = await registry.Discover(request.Scope(), key, zones, available, ct);
        return Results.Ok(new { items = hosts.Select(InstanceView.From) });
    }

    private static async Task<IResult> List(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var page = request.PageField("page", 1, 1_000_000);
        var size = request.PageField("pageSize", 20, 1000);
        var names = await registry.Services(request.Scope(), ApiInput.Namespace(request.Field("namespaceId")),
            ApiInput.Group(request.Field("group")), ct);
        return Results.Ok(new { total = names.Length, items = names.Skip((page - 1) * size).Take(size) });
    }
}
