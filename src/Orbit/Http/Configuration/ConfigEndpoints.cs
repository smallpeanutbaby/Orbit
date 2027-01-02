using System.Globalization;
using Orbit.Application.Configuration;
using Orbit.Application.Operations;
using Orbit.Domain.Configuration;
using Orbit.Application.Outage;
using Orbit.Application.Streaming;
using Orbit.Domain.Streaming;
using Orbit.Http.Streaming;

namespace Orbit.Http.Configuration;

/// <summary>将读写、找回、审批与监听统一定位到配置资源。所有操作在实际访问的键上检查权限。</summary>
internal static class ConfigEndpoints
{
    internal static void MapConfigs(this RouteGroupBuilder api)
    {
        var configs = api.MapGroup("/configs");
        configs.MapGet("", Get).WithMetadata(new OutageOperation(), TrafficClass.Reads);
        configs.MapPut("", Publish);
        configs.MapDelete("", Delete);
        configs.MapGet("/history", History);
        configs.MapPost("/restore", Restore);
        configs.MapPost("/watch", WatchChanges).WithMetadata(new OutageOperation(), new ReadOperation(), TrafficClass.Connections);
        configs.MapCatalog();
        configs.MapReleases();
    }

    private static async Task<IResult> Get(HttpRequest request, ConfigurationCenter center, OutageMirror mirror,
        RuntimeMetrics metrics, CancellationToken ct)
    {
        var key = ConfigAddress.FromQuery(request);
        request.Demand(key);
        var (scope, reader, recent) = (request.Scope(), request.Reader(), request.AcceptsRecent());
        if (recent && center.Recent(scope, key) is { } held) return Results.Ok(held);
        var result = await mirror.Config(scope, key, reader, limit => center.Get(scope, key, limit, reader, recent), ct);
        if (result.CapturedAt is { } time)
        {
            // 告知客户端这是数据库中断前的内容，并说明截止时间。
            request.HttpContext.Response.Headers["X-Orbit-Captured-At"] = time.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            metrics.Count("outage_reads");
        }
        return Results.Ok(result.Value);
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

    // 对监听项全部授权后再进入等待，避免部分返回泄露其他键的存在性。
    private static async Task<IResult> WatchChanges(HttpRequest request, ConfigurationCenter center,
        Subscriptions subscriptions, OpenStreams streams, RuntimeMetrics metrics, CancellationToken ct)
    {
        var body = await request.Body<WatchRequest>();
        var watches = body.Probes();
        foreach (var item in watches) request.Demand(item.Key);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, streams.Stopped);
        var client = new StreamClient(body.AppId, body.ClientId);
        var reader = request.Reader(client, ClientLabels.Create(body.Labels));
        if (body.TimeoutMs is < 0 or > 30_000 || watches.Any(w => w.Revision < 0))
            throw Fault.Invalid("timeoutMs 须在 0 到 30000 之间，revision 不能为负。");
        // 立即比较不构成持续监听。批量监听的每个键都必须获得授权，返回前再次核对。
        var held = watches.DistinctBy(w => w.Key).ToDictionary(w => StreamTarget.Config(w.Key), w => w.Revision);
        await using var lease = body.TimeoutMs == 0 ? null : await ActiveConnection.Open(request, subscriptions,
            client, "watch", held.Keys, stop.Token, held);
        var updates = await center.Listen(request.Scope(), watches, body.TimeoutMs, stop.Token, reader);
        if (!await new StreamAccess(request, p => watches.All(w => p.Allows(w.Key))).Current(stop.Token))
            throw new ApiError(ApiErrorCode.PermissionDenied, "监听授权已失效。");
        if (updates.Items.Length > 0) metrics.ConfigPush.Record(0, updates.ChangedAt);
        var changes = updates.Items.Select(w => new
        {
            w.Key.NamespaceId, w.Key.Group, key = w.Key.Name, w.Revision, deleted = w.Revision == 0
        });
        return Results.Ok(new { changes });
    }
}
