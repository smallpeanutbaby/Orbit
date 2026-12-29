using Orbit.Infrastructure.Database;

namespace Orbit.Hosting;

public sealed class ServerOptions
{
    public required Deployment Server { get; init; }
    public required DatabaseOptions Database { get; init; }
    public required string[] Urls { get; init; }
    public required bool AllowRemote { get; init; }
    public required Access Access { get; init; }
    public string? KeyDirectory { get; init; }

    public static ServerOptions Read(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var section = config.GetSection("Orbit");
        var remote = section.GetValue("AllowRemote", false);
        var access = new Access(section);
        if (remote && !access.Enabled)
            throw new InvalidOperationException("允许远程连接时必须设置 Orbit__AdminToken。");
        var urls = (config["urls"] ?? "http://127.0.0.1:8848")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (urls.Length == 0 || urls.Any(url => !Uri.TryCreate(url, UriKind.Absolute, out var u) ||
            !string.IsNullOrEmpty(u.UserInfo) || u.Scheme is not ("http" or "https") || (!u.IsLoopback && !remote)))
            throw new InvalidOperationException("监听地址不符合要求。远程访问需设置 Orbit__AllowRemote=true 并启用认证。");

        string SafeDirectory(string path)
        {
            var absolute = Path.GetFullPath(path, builder.Environment.ContentRootPath);
            var web = Path.GetFullPath(builder.Environment.WebRootPath ?? "wwwroot", builder.Environment.ContentRootPath);
            var relative = Path.GetRelativePath(web, absolute);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar))
                throw new InvalidOperationException("数据和密钥目录不能位于 wwwroot 下。");
            return absolute;
        }
        var db = new DatabaseOptions(section["Provider"] ?? "SQLite", section["ConnectionString"],
            SafeDirectory(section["DataDirectory"] ?? "data"));
        var mode = section["Mode"]?.ToLowerInvariant() ?? (db.Engine == Engine.SQLite ? "standalone" : "cluster");
        if (mode is not ("cluster" or "standalone") || mode == "standalone" && db.Engine != Engine.SQLite)
            throw new InvalidOperationException("Mode 支持 Cluster，SQLite 还支持 Standalone。");

        var beat = section.GetValue("NodeHeartbeatMs", 2000);
        var timeout = section.GetValue("NodeTimeoutMs", 10000);
        var lease = new LeasePolicy(section.GetValue("UnhealthyAfterMs", 15000), section.GetValue("ExpireAfterMs", 30000));
        if (beat is < 100 or > 60000 || timeout < beat * 3 || lease.UnhealthyAfterMs < 300 ||
            lease.ExpireAfterMs <= lease.UnhealthyAfterMs)
            throw new InvalidOperationException("节点心跳须为 100–60000 ms，节点超时至少为其 3 倍。实例租约须满足 300 ≤ 不健康阈值 < 过期阈值。");
        var address = section["AdvertisedAddress"] ?? urls[0];
        if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https")
            || address.Length > 512 || endpoint.UserInfo.Length + endpoint.Query.Length + endpoint.Fragment.Length != 0)
            throw new InvalidOperationException("AdvertisedAddress 必须为不含账号与查询参数的 HTTP(S) 地址。");

        var cluster = CheckId(section["ClusterId"] ?? "default");
        var node = CheckId(section["NodeId"] ?? $"{Environment.MachineName}-{new Uri(urls[0]).Port}");
        var version = typeof(ServerOptions).Assembly.GetName().Version!.ToString(3);
        return new()
        {
            Database = db, Urls = urls, Access = access, AllowRemote = remote,
            KeyDirectory = section["KeyDirectory"] is { Length: > 0 } path ? SafeDirectory(path) : null,
            Server = new(cluster, node, address, version, db.Engine.ToString(), mode == "standalone", lease, beat, timeout)
        };
    }

    public static string CheckId(string id) => id.Length is > 0 and <= 100 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? id : throw Fault.Invalid("集群与节点 ID 只能包含字母、数字、点、下划线和连字符，最长 100 字符。");
}
