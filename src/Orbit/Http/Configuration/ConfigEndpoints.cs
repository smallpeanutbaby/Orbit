using Orbit.Application.Configuration;
using Orbit.Domain.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>按资源组织配置读写、历史和修订号监听。所有响应中的版本都由数据库生成。</summary>
internal static class ConfigEndpoints
{
    internal static void MapConfigs(this RouteGroupBuilder api)
    {
        var configs = api.MapGroup("/configs");
        configs.MapGet("", Get);
        configs.MapPut("", Publish);
        configs.MapDelete("", Delete);
        configs.MapGet("/history", History);
        configs.MapPost("/watch", WatchChanges).WithMetadata(new ReadOperation());
    }

    private static async Task<IResult> Get(HttpRequest request, ConfigurationCenter center, CancellationToken ct) =>
        Results.Ok(await center.Get(request.Scope(), ConfigAddress.FromQuery(request), ct));

    private static async Task<IResult> Publish(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var command = await request.Body<PublishConfig>();
        return Results.Ok(await center.Publish(request.Scope(), command.ToChange(), ct));
    }

    private static async Task<IResult> Delete(HttpRequest request, ConfigurationCenter center, CancellationToken ct)
    {
        var raw = request.Field("expectedRevision");
        long? expected = raw is null ? null : long.TryParse(raw, out var value)
            ? value : throw Fault.Invalid("expectedRevision 须为非负整数。");
        var change = new Change(ConfigAddress.FromQuery(request), "text", null, expected);
        await center.Publish(request.Scope(), change, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> History(HttpRequest request, ConfigurationCenter center, CancellationToken ct) =>
        Results.Ok(new { items = await center.History(request.Scope(), ConfigAddress.FromQuery(request), ct) });

    // 监听不占用持续事务。响应只包含变化键及当前版本，需读取配置后再更新本地副本。
    private static async Task<IResult> WatchChanges(HttpRequest request, ConfigurationCenter center,
        IHostApplicationLifetime lifetime, CancellationToken ct)
    {
        var body = await request.Body<WatchRequest>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        var updates = await center.Listen(request.Scope(), body.Probes(), body.TimeoutMs, stop.Token);
        var changes = updates.Select(w => new
        {
            w.Key.NamespaceId, w.Key.Group, key = w.Key.Name, w.Revision, deleted = w.Revision == 0
        });
        return Results.Ok(new { changes });
    }
}
