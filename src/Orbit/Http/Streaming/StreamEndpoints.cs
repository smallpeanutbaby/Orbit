using Orbit.Application.Streaming;
using Orbit.Domain.Streaming;
using Orbit.Http.Configuration;
using Orbit.Http.Naming;

namespace Orbit.Http.Streaming;

/// <summary>配置和服务共用 SSE 生命周期。订阅者目录包含操作者与节点信息，只有管理员可以查看。</summary>
internal static class StreamEndpoints
{
    internal static void MapStreams(this RouteGroupBuilder api)
    {
        api.MapGet("/configs/stream", Config);
        api.MapGet("/services/stream", Service);
        api.MapGet("/subscriptions", List).WithMetadata(new AdminOnly());
    }

    private static Task Config(HttpRequest request, Subscriptions subscriptions, IHostApplicationLifetime lifetime)
    {
        var key = ConfigAddress.FromQuery(request);
        request.Demand(key);
        var client = new StreamClient(request.Field("appId"), request.Field("clientId"));
        long? previous = null;

        object? Select(StreamSnapshot snapshot)
        {
            var revision = snapshot.ForClient(client.ClientId);
            if (previous == revision) return null;
            previous = revision;
            return new { key.NamespaceId, key.Group, key = key.Name, revision, deleted = revision == 0 };
        }

        return EventWriter.Run(request, subscriptions, lifetime, StreamTarget.Config(key), client,
            p => p.Allows(key), Select);
    }

    private static Task Service(HttpRequest request, Subscriptions subscriptions, IHostApplicationLifetime lifetime)
    {
        var key = InstanceAddress.ForService(request.Field("namespaceId"), request.Field("group"), request.Field("service"));
        request.Demand(key);
        var client = new StreamClient(request.Field("appId"), request.Field("clientId"));
        var zones = (request.Field("zones") ?? "").Split(',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (!bool.TryParse(request.Field("availableOnly") ?? "false", out var available))
            throw Fault.Invalid("availableOnly 只能为 true 或 false。");
        (string, bool)[]? previous = null;

        object? Select(StreamSnapshot snapshot)
        {
            var items = snapshot.Hosts.Where(h => (zones.Count == 0 || zones.Contains(h.ClusterName)) &&
                (!available || h.IsAvailable())).Select(InstanceView.From).ToArray();
            var current = items.Select(item => (item.StateTag, item.Healthy)).ToArray();
            // 纯续约只改变 lastBeat，避免对所有消费端反复广播相同的路由表。
            if (previous is not null && previous.SequenceEqual(current)) return null;
            previous = current;
            return new { items };
        }

        return EventWriter.Run(request, subscriptions, lifetime, StreamTarget.Service(key), client,
            p => p.Allows(key), Select);
    }

    private static async Task<IResult> List(HttpRequest request, Subscriptions subscriptions, CancellationToken ct)
    {
        var kind = request.Field("kind");
        if (kind is not (null or "service" or "config")) throw Fault.Invalid("kind 须为 service 或 config。");
        var filter = new SubscriptionFilter(ApiInput.Namespace(request.Field("namespaceId")), kind,
            request.Field("group") is { } group ? ApiInput.Group(group) : null,
            request.Field("name") is { } name ? ApiInput.Name(name, "name") : null,
            new StreamClient(request.Field("appId"), null).AppId,
            request.PageField("page", 1, 1_000_000), request.PageField("pageSize", 50, 500));
        return Results.Ok(await subscriptions.List(request.Scope(), filter, ct));
    }
}
