namespace Orbit;

public static class ConfigApi
{
    public static void MapConfig(this WebApplication app, ConfigCenter center)
    {
        const string path = "/nacos/v1/cs/configs";
        app.MapGet(path, async (HttpRequest r) =>
        {
            var current = center.Get((await Inputs.Read(r)).Config());
            var headers = r.HttpContext.Response.Headers;
            headers["Content-MD5"] = current.Md5;
            headers["X-Config-Revision"] = current.Revision.ToString();
            headers["Last-Modified"] = DateTimeOffset.FromUnixTimeMilliseconds(current.ModifiedAt).ToString("R");
            return Results.Text(current.Content, "text/plain; charset=utf-8");
        });
        app.MapMethods(path, ["POST", "DELETE"], async (HttpRequest r) =>
        {
            center.Write(await Inputs.Read(r), HttpMethods.IsDelete(r.Method));
            return Results.Text("true");
        });
        app.MapPost(path + "/listener", async (HttpRequest r, CancellationToken aborted) =>
        {
            var p = await Inputs.Read(r);
            var timeout = 30000;
            if (r.Headers.TryGetValue("Long-Pulling-Timeout", out var ms) &&
                (!int.TryParse(ms.ToString(), out timeout) || timeout < 0))
                throw ApiError.Invalid("Long-Pulling-Timeout 应为非负毫秒数。");
            if (r.Headers["Long-Pulling-Timeout-No-Hang-Up"] == "true") timeout = 0;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                aborted, app.Lifetime.ApplicationStopping);
            var result = await center.Listen(p.Required("Listening-Configs"), Math.Min(timeout, 30000), stop.Token);
            return Results.Text(result);
        });
    }

    public static void MapConsole(this WebApplication app, Registry registry, ConfigCenter center, Storage store)
    {
        app.MapGet("/api/overview", async (HttpRequest r) =>
        {
            var ns = (await Inputs.Read(r)).NamespaceId;
            var hosts = registry.Snapshot();
            var configs = center.Snapshot();
            return Results.Json(new
            {
                namespaceId = ns,
                namespaces = hosts.Select(h => h.NamespaceId).Concat(configs.Select(c => c.NamespaceId))
                    .Append("public").Append(ns).Distinct().Order(StringComparer.Ordinal),
                instances = hosts.Where(h => h.NamespaceId == ns)
                    .OrderBy(h => h.ServiceName).ThenBy(h => h.GroupName).ThenBy(h => h.Ip).ThenBy(h => h.Port),
                configs = configs.Where(c => c.NamespaceId == ns).OrderByDescending(c => c.Revision)
            });
        });
        app.MapGet("/api/history", async (HttpRequest r) =>
            Results.Json(store.LoadVersions((await Inputs.Read(r)).Config())));
    }
}
