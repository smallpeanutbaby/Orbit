using Orbit.Application.Streaming;
using Orbit.Domain.Common;
using Orbit.Domain.Identity;
using Orbit.Domain.Streaming;
using Orbit.Http.Configuration;
using Orbit.Http.Naming;

namespace Orbit.Http.Streaming;

/// <summary>配置和服务共用 SSE 生命周期。订阅者目录包含操作者与节点信息，只有管理员可以查看。</summary>
internal static class StreamEndpoints
{
    internal static void MapStreams(this RouteGroupBuilder api)
    {
        api.MapGet("/configs/stream", Config).WithMetadata(new OutageOperation(), TrafficClass.Connections);
        api.MapGet("/services/stream", Service).WithMetadata(new OutageOperation(), TrafficClass.Connections);
        api.MapGet("/subscriptions", List).WithMetadata(new AdminOnly());
    }

    private static Task Config(HttpRequest request)
    {
        var client = new StreamClient(request.Field("appId"), request.Field("clientId"));
        var reader = request.Reader();
        if (Pattern(request, "key") is { } pattern)
        {
            var (ns, group) = (ApiInput.Namespace(request.Field("namespaceId")), ApiInput.Group(request.Field("group")));
            request.DemandConfigs(ns, group);
            return EventWriter.Run(request, new(ns, group, StreamTarget.ConfigKind, pattern, true), client,
                p => p.AllowsConfigs(ns, group), new ConfigFamily(ns, group, reader).Select);
        }
        var key = ConfigAddress.FromQuery(request);
        request.Demand(key);
        long? previous = null;

        IReadOnlyList<byte[]> Select(StreamSnapshot snapshot, Permissions permissions)
        {
            var revision = snapshot.ForReader(reader);
            if (previous == revision) return [];
            previous = revision;
            return [ConfigFamily.Changed(key, revision)];
        }

        return EventWriter.Run(request, StreamTarget.Config(key), client, p => p.Allows(key), Select,
            revision: () => previous ?? 0);
    }

    private static Task Service(HttpRequest request)
    {
        var client = new StreamClient(request.Field("appId"), request.Field("clientId"));
        var filter = new InstanceFilter((request.Field("zones") ?? "").Split(',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), Flag(request, "availableOnly"));
        var frames = new ServiceFrames(filter, Flag(request, "incremental"));
        if (Pattern(request, "service") is { } pattern)
        {
            var (ns, group) = (ApiInput.Namespace(request.Field("namespaceId")), ApiInput.Group(request.Field("group")));
            request.DemandServices(ns, group);
            return EventWriter.Run(request, new(ns, group, StreamTarget.ServiceKind, pattern, true), client,
                p => p.AllowsServices(ns, group), new ServiceFamily(ns, group, frames).Select,
                paced: !frames.Incremental, compressible: true);
        }
        var key = InstanceAddress.ForService(request.Field("namespaceId"), request.Field("group"), request.Field("service"));
        request.Demand(key);
        ServiceView? previous = null;

        IReadOnlyList<byte[]> Select(StreamSnapshot snapshot, Permissions permissions)
        {
            var current = snapshot.View(filter);
            var frame = frames.Next(key.ServiceName, current, previous);
            previous = current;
            return frame is null ? [] : [frame];
        }

        return EventWriter.Run(request, StreamTarget.Service(key), client, p => p.Allows(key), Select,
            paced: !frames.Incremental, compressible: true);
    }

    // 名称本身可以含有星号，因此按模式订阅使用单独的参数，不能与名称同时出现。
    private static string? Pattern(HttpRequest request, string name)
    {
        if (request.Field("pattern") is not { } raw) return null;
        if (request.Field(name) is not null) throw Fault.Invalid($"{name} 与 pattern 只能填写一个。");
        return NamePattern.Parse(ApiInput.Name(raw, "pattern")).Text;
    }

    private static bool Flag(HttpRequest request, string name) =>
        bool.TryParse(request.Field(name) ?? "false", out var value) ? value
            : throw Fault.Invalid(name + " 只能为 true 或 false。");

    private static async Task<IResult> List(HttpRequest request, Subscriptions subscriptions, RevisionCheck revisions, CancellationToken ct)
    {
        var kind = request.Field("kind");
        if (kind is not (null or StreamTarget.ServiceKind or StreamTarget.ConfigKind)) throw Fault.Invalid("kind 须为 service 或 config。");
        var filter = new SubscriptionFilter(ApiInput.Namespace(request.Field("namespaceId")), kind,
            request.Field("group") is { } group ? ApiInput.Group(group) : null,
            request.Field("name") is { } name ? ApiInput.Name(name, "name") : null,
            new StreamClient(request.Field("appId"), null).AppId,
            request.PageField("page", 1, 1_000_000), request.PageField("pageSize", 50, 500));
        var page = await subscriptions.List(request.Scope(), filter, ct);
        return Results.Ok(await revisions.Apply(request.Scope(), filter, page, ct));
    }
}
