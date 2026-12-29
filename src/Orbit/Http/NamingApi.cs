namespace Orbit.Http;

public static class NamingApi
{
    public static void MapNaming(this WebApplication app, Registry registry, Deployment server)
    {
        var api = app.MapGroup("/nacos/v1/ns");
        Task<LeasePolicy> Policy(HttpRequest r, CancellationToken ct) =>
            r.Scope().ClusterId == server.ClusterId ? Task.FromResult(server.Lease) : registry.Policy(r.Scope(), ct);

        static object View(Instance h, LeasePolicy policy) => new
        {
            instanceId = $"{h.Ip}#{h.Port}#{h.ClusterName}#{h.Identity().Service.FullName}",
            h.Ip, h.Port, h.Weight, h.Healthy, h.Enabled, h.Ephemeral, h.ClusterName,
            serviceName = h.Identity().Service.FullName, h.Metadata, h.LastBeat,
            instanceHeartBeatInterval = policy.BeatIntervalMs,
            instanceHeartBeatTimeOut = policy.UnhealthyAfterMs,
            ipDeleteTimeout = policy.ExpireAfterMs
        };

        api.MapMethods("/instance", ["POST", "PUT"], async (HttpRequest r, CancellationToken ct) =>
        {
            var p = await Inputs.Read(r);
            bool? Optional(string key) => p.Get(key) is null ? null : p.Flag(key, false);
            var patch = new InstancePatch(p.Get("weight") is null ? null : p.Weight(1), Optional("enabled"),
                Optional("healthy"), Optional("ephemeral"), p.Metadata());
            await registry.Register(r.Scope(), p.Host(), patch, HttpMethods.IsPut(r.Method),
                p.Flag("createOnly", false), ct);
            return Results.Text("ok");
        });
        api.MapDelete("/instance", async (HttpRequest r, CancellationToken ct) =>
        {
            await registry.Remove(r.Scope(), (await Inputs.Read(r)).Host(), ct);
            return Results.Text("ok");
        });
        api.MapGet("/instance", async (HttpRequest r, CancellationToken ct) =>
            Results.Json(View(await registry.Get(r.Scope(), (await Inputs.Read(r)).Host(), ct), await Policy(r, ct))));

        api.MapPut("/instance/beat", async (HttpRequest r, CancellationToken ct) =>
        {
            var policy = await Policy(r, ct);
            var found = await registry.Beat(r.Scope(), (await Inputs.Read(r)).Host(heartbeat: true), ct);
            return Results.Json(new
            {
                code = found ? 10200 : 20404, clientBeatInterval = policy.BeatIntervalMs,
                lightBeatEnabled = true
            });
        });

        api.MapGet("/instance/list", async (HttpRequest r, CancellationToken ct) =>
        {
            var p = await Inputs.Read(r);
            var service = p.Service();
            var clusters = p.Get("clusters") ?? "";
            var selected = clusters.Split(',', StringSplitOptions.TrimEntries |
                StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var policy = await Policy(r, ct);
            var hosts = (await registry.Discover(r.Scope(), service, selected, p.Flag("healthyOnly", false), ct))
                .Select(h => View(h, policy)).ToArray();
            return Results.Json(new
            {
                name = service.FullName, service.GroupName, clusters, cacheMillis = 1000, hosts,
                lastRefTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                checksum = "", allIPs = false, reachProtectionThreshold = false, valid = true
            });
        });

        api.MapGet("/service/list", async (HttpRequest r, CancellationToken ct) =>
        {
            var p = await Inputs.Read(r);
            var group = Inputs.Name(p.Get("groupName"), "groupName", Inputs.DefaultGroup);
            var page = p.Number("pageNo", 1, 1, 1000000);
            var size = p.Number("pageSize", 20, 1, 1000);
            var names = await registry.Services(r.Scope(), p.NamespaceId, group, ct);
            return Results.Json(new { count = names.Length, doms = names.Skip((page - 1) * size).Take(size) });
        });
    }
}
