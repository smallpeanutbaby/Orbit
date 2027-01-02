using Orbit.Application.Naming;
using Orbit.Application.Streaming;

namespace Orbit.Http.Naming;

/// <summary>按服务查找实例或分页列出命名空间内的服务。可用区过滤独立于服务端集群。</summary>
internal static class ServiceEndpoints
{
    internal static void MapServices(this RouteGroupBuilder api)
    {
        api.MapGet("/services", List).WithMetadata(new OutageOperation());
        api.MapGet("/services/instances", Discover).WithMetadata(new OutageOperation(), TrafficClass.Reads);
        api.MapGet("/services/settings", Settings);
        api.MapPut("/services/settings", Configure);
        api.MapDelete("/services/settings", Reset);
    }

    private static async Task<IResult> Discover(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var key = InstanceAddress.ForService(request.Field("namespaceId"), request.Field("group"), request.Field("service"));
        request.Demand(key);
        var zones = (request.Field("zones") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (!bool.TryParse(request.Field("availableOnly") ?? "false", out var available))
            throw Fault.Invalid("availableOnly 只能为 true 或 false。");
        var found = await registry.Discover(request.Scope(), key, new InstanceFilter(zones, available), ct, request.AcceptsRecent());
        return Results.Ok(new { items = found.Items.Select(item => InstanceView.From(item.Host, item.StateTag)), found.Protected });
    }

    private static async Task<IResult> Settings(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var key = InstanceAddress.ForService(request.Field("namespaceId"), request.Field("group"), request.Field("service"));
        request.Demand(key);
        return Results.Ok(ServiceSettingsView.From(await registry.Settings(request.Scope(), key, ct)));
    }

    private static async Task<IResult> Configure(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var settings = (await request.Body<ServiceSettingsRequest>()).ToSettings();
        request.Demand(settings.Service, true);
        return Results.Ok(ServiceSettingsView.From(await registry.Configure(request.Scope(), settings, ct)));
    }

    private static async Task<IResult> Reset(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var key = InstanceAddress.ForService(request.Field("namespaceId"), request.Field("group"), request.Field("service"));
        request.Demand(key, true);
        await registry.Reset(request.Scope(), key, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> List(HttpRequest request, Registry registry, CancellationToken ct)
    {
        var page = request.PageField("page", 1, 1_000_000);
        var size = request.PageField("pageSize", 20, 1000);
        var ns = ApiInput.Namespace(request.Field("namespaceId"));
        var group = ApiInput.Group(request.Field("group"));
        request.DemandServices(ns, group);
        var filter = new ServiceFilter(ns, group, page, size, request.Permissions());
        return Results.Ok(await registry.Services(request.Scope(), filter, ct));
    }
}
