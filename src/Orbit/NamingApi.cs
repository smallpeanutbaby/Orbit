namespace Orbit;

public static class NamingApi
{
    public static void MapNaming(this WebApplication app, Registry registry, Settings settings)
    {
        var api = app.MapGroup("/nacos/v1/ns");
        object View(Instance h) => new
        {
            instanceId = $"{h.Ip}#{h.Port}#{h.ClusterName}#{h.Key.Service.FullName}",
            h.Ip, h.Port, h.Weight, h.Healthy, h.Enabled, h.Ephemeral, h.ClusterName,
            serviceName = h.Key.Service.FullName, h.Metadata, h.LastBeat,
            instanceHeartBeatInterval = settings.BeatIntervalMs,
            instanceHeartBeatTimeOut = settings.UnhealthyAfterMs,
            ipDeleteTimeout = settings.ExpireAfterMs
        };

        api.MapMethods("/instance", ["POST", "PUT"], async (HttpRequest r) =>
        {
            registry.Register(await Inputs.Read(r), HttpMethods.IsPut(r.Method));
            return Results.Text("ok");
        });
        api.MapDelete("/instance", async (HttpRequest r) =>
        {
            registry.Remove((await Inputs.Read(r)).Host());
            return Results.Text("ok");
        });
        api.MapGet("/instance", async (HttpRequest r) =>
            Results.Json(View(registry.Get((await Inputs.Read(r)).Host()))));

        api.MapPut("/instance/beat", async (HttpRequest r) =>
        {
            var found = registry.Beat((await Inputs.Read(r)).Host(heartbeat: true));
            return Results.Json(new
            {
                code = found ? 10200 : 20404, clientBeatInterval = settings.BeatIntervalMs,
                lightBeatEnabled = true
            });
        });

        api.MapGet("/instance/list", async (HttpRequest r) =>
        {
            var p = await Inputs.Read(r);
            var service = p.Service();
            var healthyOnly = p.Flag("healthyOnly", false);
            var clusters = p.Get("clusters") ?? "";
            var selected = clusters.Split(',', StringSplitOptions.TrimEntries |
                StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var hosts = registry.Snapshot()
                .Where(h => h.Key.Service == service && (selected.Count == 0 || selected.Contains(h.ClusterName))
                    && (!healthyOnly || (h.Healthy && h.Enabled && h.Weight > 0)))
                .OrderBy(h => h.Ip).ThenBy(h => h.Port).Select(View).ToArray();
            return Results.Json(new
            {
                name = service.FullName, service.GroupName, clusters, cacheMillis = 1000, hosts,
                lastRefTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                checksum = "", allIPs = false, reachProtectionThreshold = false, valid = true
            });
        });

        api.MapGet("/service/list", async (HttpRequest r) =>
        {
            var p = await Inputs.Read(r);
            var ns = p.NamespaceId;
            var group = Inputs.Name(p.Get("groupName"), "groupName", Inputs.DefaultGroup);
            var page = p.Number("pageNo", 1, 1, 1000000);
            var size = p.Number("pageSize", 20, 1, 1000);
            var names = registry.Snapshot().Where(h => h.NamespaceId == ns && h.GroupName == group)
                .Select(h => h.ServiceName).Distinct().Order(StringComparer.Ordinal).ToArray();
            return Results.Json(new { count = names.Length, doms = names.Skip((page - 1) * size).Take(size) });
        });
    }
}
