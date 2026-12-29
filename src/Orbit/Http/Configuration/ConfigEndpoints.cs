using Orbit.Application.Configuration;
using Orbit.Domain.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>将读写、找回、审批与监听统一定位到配置资源。所有操作在实际访问的键上检查权限。</summary>
internal static class ConfigEndpoints
{
    internal static void MapConfigs(this RouteGroupBuilder api)
    {
        var configs = api.MapGroup("/configs");
        configs.MapGet("", Get);
        configs.MapPut("", Publish);
        configs.MapDelete("", Delete);
        configs.MapGet("/history", History);
        configs.MapPost("/restore", Restore);
        configs.MapPost("/watch", WatchChanges).WithMetadata(new ReadOperation());
        configs.MapCatalog();
        configs.MapReleases();
    }

    private static async Task<IResult> Get(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var key = ConfigAddress.FromQuery(request);
        request.Demand(key);
        var clientId = ClientId(request.Field("clientId"));
        return Results.Ok(await center.Get(request.Scope(), key, ct, clientId));
    }

    private static async Task<IResult> Publish(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var change = (await request.Body<PublishConfig>()).ToChange();
        request.Demand(change.Key, write: true);
        return Results.Ok(await center.Publish(request.Scope(), change, ct));
    }

    private static async Task<IResult> Delete(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var raw = request.Field("expectedRevision");
        long? expected = raw is null ? null : long.TryParse(raw, out var value)
            ? value : throw Fault.Invalid("expectedRevision 须为非负整数。");
        var change = new Change(ConfigAddress.FromQuery(request), "text", null, expected);
        request.Demand(change.Key, write: true);
        await center.Publish(request.Scope(), change, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> History(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var key = ConfigAddress.FromQuery(request);
        request.Demand(key);
        return Results.Ok(new { items = await center.History(request.Scope(), key, ct) });
    }

    private static async Task<IResult> Restore(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var command = await request.Body<RestoreRequest>();
        var key = command.Identity();
        request.Demand(key, write: true);
        return Results.Ok(await center.Restore(request.Scope(), key, command.Revision,
            command.ExpectedRevision ?? throw Fault.Invalid("恢复时需要 expectedRevision。"), ct));
    }

    private static string? ClientId(string? value) => value is null ? null : ApiInput.Name(value, "clientId");

    // 对监听项全部授权后再进入等待，避免部分返回泄露其他键的存在性。
    private static async Task<IResult> WatchChanges(HttpRequest request, ConfigurationCenter center,
        IHostApplicationLifetime lifetime, CancellationToken ct)
    {
        var body = await request.Body<WatchRequest>();
        var watches = body.Probes();
        foreach (var item in watches) request.Demand(item.Key);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        var updates = await center.Listen(request.Scope(), watches, body.TimeoutMs, stop.Token, ClientId(body.ClientId));
        var changes = updates.Select(w => new
        {
            w.Key.NamespaceId, w.Key.Group, key = w.Key.Name, w.Revision, deleted = w.Revision == 0
        });
        return Results.Ok(new { changes });
    }
}
