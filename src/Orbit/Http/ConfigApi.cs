using System.Net;

namespace Orbit.Http;

public static class ConfigApi
{
    public static void MapConfig(this WebApplication app, ConfigurationCenter center)
    {
        const string path = "/nacos/v1/cs/configs";
        app.MapGet(path, async (HttpRequest r, CancellationToken ct) =>
        {
            var current = await center.Get(r.Scope(), (await Inputs.Read(r)).Config(), ct);
            var headers = r.HttpContext.Response.Headers;
            headers["Content-MD5"] = current.Md5;
            headers["X-Config-Revision"] = current.Revision.ToString();
            headers["Last-Modified"] = DateTimeOffset.FromUnixTimeMilliseconds(current.ModifiedAt).ToString("R");
            return Results.Text(current.Content, "text/plain; charset=utf-8");
        });
        app.MapMethods(path, ["POST", "DELETE"], async (HttpRequest r, CancellationToken ct) =>
        {
            var p = await Inputs.Read(r);
            var change = new Change(p.Config(), Inputs.Name(p.Get("type"), "type", "text").ToLowerInvariant(),
                HttpMethods.IsDelete(r.Method) ? null : p.Required("content"), p.ExpectedRevision());
            await center.Publish(r.Scope(), change, ct);
            return Results.Text("true");
        });
        app.MapPost(path + "/listener", async (HttpRequest r, CancellationToken aborted) =>
        {
            var p = await Inputs.Read(r);
            var timeout = 30000;
            if (r.Headers.TryGetValue("Long-Pulling-Timeout", out var ms) &&
                (!int.TryParse(ms.ToString(), out timeout) || timeout < 0))
                throw Fault.Invalid("Long-Pulling-Timeout 应为非负毫秒数。");
            if (r.Headers["Long-Pulling-Timeout-No-Hang-Up"] == "true") timeout = 0;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                aborted, app.Lifetime.ApplicationStopping);
            var packet = p.Required("Listening-Configs");
            if (packet.Count(c => c == '\x01') > 256) throw Fault.Invalid("最多同时监听 256 条配置。");
            var pairs = packet.Split('\x01', StringSplitOptions.RemoveEmptyEntries)
                .Select(Parse).ToArray();
            var changes = await center.Listen(r.Scope(), pairs.Select(x => x.Watch).ToArray(),
                Math.Min(timeout, 30000), stop.Token);
            var changed = changes.ToHashSet();
            return Results.Text(WebUtility.UrlEncode(string.Concat(
                pairs.Where(x => changed.Contains(x.Watch)).Select(x => x.Reply))));
        }).WithMetadata(new ReadOperation());
    }

    private static (Watch Watch, string Reply) Parse(string row)
    {
        var f = row.Split('\x02');
        if (f.Length is not (3 or 4) || (f[2].Length != 0 &&
            (f[2].Length != 32 || !f[2].All(char.IsAsciiHexDigit))))
            throw Fault.Invalid("Listening-Configs 记录格式不正确。");
        var tenant = f.Length == 4 ? f[3] : "";
        var key = new ConfigKey(Inputs.Name(tenant, "tenant", "public"),
            Inputs.Name(f[1], "group", Inputs.DefaultGroup), Inputs.Name(f[0], "dataId"));
        var suffix = string.IsNullOrEmpty(tenant) ? "" : "\x02" + tenant;
        return (new Watch(key, f[2]), f[0] + "\x02" + f[1] + suffix + "\x01");
    }
}
