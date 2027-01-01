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

    private static Task Config(HttpRequest request, IHostApplicationLifetime lifetime)
    {
        var key = ConfigAddress.FromQuery(request);
        request.Demand(key);
        var client = new StreamClient(request.Field("appId"), request.Field("clientId"));
        var reader = request.Reader();
        long? previous = null;

        byte[]? Select(StreamSnapshot snapshot)
        {
            var revision = snapshot.ForReader(reader);
            if (previous == revision) return null;
            previous = revision;
            return EventFrame.Encode(StreamTarget.ConfigKind,
                new { key.NamespaceId, key.Group, key = key.Name, revision, deleted = revision == 0 });
        }

        return EventWriter.Run(request, lifetime, StreamTarget.Config(key), client,
            p => p.Allows(key), Select);
    }

    private static Task Service(HttpRequest request, IHostApplicationLifetime lifetime)
    {
        var key = InstanceAddress.ForService(request.Field("namespaceId"), request.Field("group"), request.Field("service"));
        request.Demand(key);
        var client = new StreamClient(request.Field("appId"), request.Field("clientId"));
        var filter = new InstanceFilter((request.Field("zones") ?? "").Split(',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), Flag(request, "availableOnly"));
        var incremental = Flag(request, "incremental");
        ServiceView? previous = null;

        byte[]? Select(StreamSnapshot snapshot)
        {
            var current = snapshot.View(filter);
            var changes = previous is null ? null : current.ChangesSince(previous);
            previous = current;
            // 纯续约只改变 lastBeat，避免对所有消费端反复广播相同的路由表。
            if (changes is { IsEmpty: true }) return null;
            return incremental && changes is { IsMinor: true }
                ? EventFrame.Share(changes, "service-changes", delta => new
                {
                    updated = delta.Updated.Select(View),
                    removed = delta.Removed.Select(address => new { zone = address.ClusterName, address.Ip, address.Port }),
                    delta.Total, delta.Protected
                })
                : EventFrame.Share(current, StreamTarget.ServiceKind, view => new { items = view.Items.Select(View), view.Protected });
        }

        return EventWriter.Run(request, lifetime, StreamTarget.Service(key), client,
            p => p.Allows(key), Select, paced: !incremental, compressible: true);

        static InstanceView View(ServiceItem item) => InstanceView.From(item.Host, item.StateTag);
    }

    private static bool Flag(HttpRequest request, string name) =>
        bool.TryParse(request.Field(name) ?? "false", out var value) ? value
            : throw Fault.Invalid(name + " 只能为 true 或 false。");

    private static async Task<IResult> List(HttpRequest request, Subscriptions subscriptions, CancellationToken ct)
    {
        var kind = request.Field("kind");
        if (kind is not (null or StreamTarget.ServiceKind or StreamTarget.ConfigKind)) throw Fault.Invalid("kind 须为 service 或 config。");
        var filter = new SubscriptionFilter(ApiInput.Namespace(request.Field("namespaceId")), kind,
            request.Field("group") is { } group ? ApiInput.Group(group) : null,
            request.Field("name") is { } name ? ApiInput.Name(name, "name") : null,
            new StreamClient(request.Field("appId"), null).AppId,
            request.PageField("page", 1, 1_000_000), request.PageField("pageSize", 50, 500));
        return Results.Ok(await subscriptions.List(request.Scope(), filter, ct));
    }
}
