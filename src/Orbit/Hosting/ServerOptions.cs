using System.Net;
using Orbit.Infrastructure.Database;
using Orbit.Application.Clusters;
using Orbit.Application.Dns;
using Orbit.Application.Outage;
using Orbit.Application.Caching;
using Orbit.Application.Operations;
using Orbit.Domain.Naming;

namespace Orbit.Hosting;

/// <summary>在启动时解析并验证宿主配置，向下层分别交付部署信息和数据库选项。</summary>
public sealed class ServerOptions
{
    /// <summary>本次部署的节点身份、运行模式和两类租约。</summary>
    public required Deployment Server { get; init; }

    /// <summary>存储引擎与连接设置，连接字符串不进入控制台快照。</summary>
    public required DatabaseOptions Database { get; init; }

    /// <summary>HTTP 服务监听地址。首个地址还用于生成默认节点名和展示地址。</summary>
    public required string[] Urls { get; init; }

    /// <summary>是否接受其他机器的请求。开启时不能关闭认证。</summary>
    public required bool AllowRemote { get; init; }

    /// <summary>可以提交来源地址和协议的反向代理。为空时忽略全部转发头。</summary>
    public required IReadOnlyList<IPNetwork> TrustedProxies { get; init; }

    /// <summary>启动时构建的角色与令牌映射。</summary>
    public required Access Access { get; init; }

    /// <summary>数据库中断期间使用内存副本的限制。SQLite 与进程在同一台机器上，不需要副本。</summary>
    public OutagePolicy Outage { get; init; } = OutagePolicy.Disabled;

    /// <summary>最近读过的配置和实例列表最多占用的内存。</summary>
    public CachePolicy Cache { get; init; } = CachePolicy.Disabled;

    /// <summary>节点的流量上限，默认不限。</summary>
    public TrafficLimits Limits { get; init; } = new();

    /// <summary>收到停止信号后继续服务的时长，用于把长连接迁到其他节点。为零时立即停止。</summary>
    public TimeSpan DrainTime { get; init; }

    /// <summary>实例的连接断开后，等待多久没有重新连接才移除实例。为零时不提前移除。</summary>
    public TimeSpan DisconnectGrace { get; init; }

    /// <summary>DNS 服务的监听地址，为空时不提供。</summary>
    public IPEndPoint[] DnsEndpoints { get; init; } = [];

    /// <summary>DNS 服务的名称后缀、命名空间和缓存时间。</summary>
    public DnsSettings Dns { get; init; } = new("orbit", ["public"], 5);

    /// <summary>可选的登录票据保护密钥目录。未指定时密钥生命周期与当前进程一致。</summary>
    public string? KeyDirectory { get; init; }

    /// <summary>在打开数据库和监听端口之前校验地址、认证、目录、集群标识和时序约束。</summary>
    public static ServerOptions Read(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var section = config.GetSection("Orbit");
        var remote = section.GetValue("AllowRemote", false);
        var access = new Access(section);
        if (remote && !access.Enabled)
            throw new InvalidOperationException("Orbit__AllowAnonymous=true 只能用于本机访问，不能与 Orbit__AllowRemote=true 同时设置。");
        var urls = (config["urls"] ?? "http://127.0.0.1:8848")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (urls.Length == 0 || urls.Any(url => !Uri.TryCreate(url, UriKind.Absolute, out var u) ||
            !string.IsNullOrEmpty(u.UserInfo) || u.Scheme is not ("http" or "https") || (!u.IsLoopback && !remote)))
            throw new InvalidOperationException("监听地址不符合要求。远程访问需设置 Orbit__AllowRemote=true。");

        var proxies = ReadProxies(section["TrustedProxies"]);
        if (proxies.Length > 0 && !remote)
            throw new InvalidOperationException("设置 Orbit__TrustedProxies 时须同时设置 Orbit__AllowRemote=true。");

        // 相对路径统一以内容根目录为基准，避免数据库和密钥落在静态文件目录内。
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

        // 节点心跳和业务实例续约是两套时钟，修改其中之一不会调整另一套。
        var beat = section.GetValue("NodeHeartbeatMs", 2000);
        var timeout = section.GetValue("NodeTimeoutMs", 10000);
        var lease = new LeasePolicy(section.GetValue("UnhealthyAfterMs", 15000), section.GetValue("ExpireAfterMs", 30000));
        if (beat is < 100 or > 60000 || timeout < beat * 3 || lease.UnhealthyAfterMs < 300 ||
            lease.ExpireAfterMs <= lease.UnhealthyAfterMs)
            throw new InvalidOperationException("节点心跳须为 100–60000 ms，节点超时至少为其 3 倍。实例租约须满足 300 ≤ 不健康阈值 < 过期阈值。");
        var address = CheckAddress("AdvertisedAddress", section["AdvertisedAddress"] ?? urls[0]);
        var peer = CheckAddress("PeerAddress", section["PeerAddress"] ?? address);
        var outage = db.Engine == Engine.SQLite ? OutagePolicy.Disabled : ReadOutage(section);

        var cluster = CheckId(section["ClusterId"] ?? "default");
        var node = CheckId(section["NodeId"] ?? $"{Environment.MachineName}-{new Uri(urls[0]).Port}");
        var version = typeof(ServerOptions).Assembly.GetName().Version!.ToString(3);
        return new()
        {
            Outage = outage,
            Cache = ReadCachePolicy(section),
            Limits = ReadLimits(section.GetSection("Limits")),
            DrainTime = ReadDrainTime(section),
            DisconnectGrace = ReadDisconnectGrace(section),
            DnsEndpoints = ReadDnsEndpoints(section["Dns:Listen"], remote),
            Dns = new DnsSettings(section["Dns:Suffix"] ?? "orbit", Items(section["Dns:Namespaces"] ?? "public"), section.GetValue("Dns:TtlSeconds", 5)).Check(),
            Database = db, Urls = urls, Access = access, AllowRemote = remote, TrustedProxies = proxies,
            KeyDirectory = section["KeyDirectory"] is { Length: > 0 } path ? SafeDirectory(path) : null,
            Server = new(cluster, node, address, version, db.Engine.ToString(), mode == "standalone", lease, beat, timeout)
            {
                RequireApproval = section.GetValue<bool>("RequireApproval"),
                PeerAddress = outage is { Enabled: true, Services: true } ? peer : null
            }
        };
    }

    private static string CheckAddress(string name, string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var endpoint) && endpoint.Scheme is ("http" or "https") && address.Length <= 512 &&
            endpoint.UserInfo.Length + endpoint.Query.Length + endpoint.Fragment.Length == 0 ? address
            : throw new InvalidOperationException($"{name} 必须为不含账号与查询参数的 HTTP(S) 地址。");

    private static OutagePolicy ReadOutage(IConfigurationSection section)
    {
        var minutes = section.GetValue("OutageReadMinutes", 30);
        var megabytes = section.GetValue("OutageCacheMb", 64);
        if (minutes is < 0 or > 1440 || megabytes is < 1 or > 4096)
            throw new InvalidOperationException("Orbit__OutageReadMinutes 须为 0 到 1440，Orbit__OutageCacheMb 须为 1 到 4096。");
        return new(TimeSpan.FromMinutes(minutes), megabytes * 1024L * 1024) { Services = section.GetValue("OutageServices", true) };
    }

    private static TimeSpan ReadDrainTime(IConfigurationSection section)
    {
        var seconds = section.GetValue("DrainSeconds", 0);
        if (seconds is < 0 or > 300) throw new InvalidOperationException("Orbit__DrainSeconds 须为 0 到 300。");
        return TimeSpan.FromSeconds(seconds);
    }

    // 客户端会在半秒内重新连接，时间太短会误删仍在运行的实例。
    private static TimeSpan ReadDisconnectGrace(IConfigurationSection section)
    {
        var milliseconds = section.GetValue("DisconnectGraceMs", 2000);
        if (milliseconds is not (0 or >= 1000 and <= 60_000))
            throw new InvalidOperationException("Orbit__DisconnectGraceMs 须为 1000 到 60000，或者为 0 表示不提前移除。");
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private static string[] Items(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // DNS 查询没有账号，因此只接受明确写出的地址，开放给其他机器时与 HTTP 使用同一个开关。
    private static IPEndPoint[] ReadDnsEndpoints(string? value, bool remote)
    {
        IPEndPoint[] endpoints = [.. Items(value).Select(item => IPEndPoint.TryParse(item, out var endpoint) && endpoint.Port > 0 ? endpoint
            : throw new InvalidOperationException("Orbit__Dns__Listen 须为逗号分隔的 IP 地址和端口，例如 127.0.0.1:8653。"))];
        if (!remote && endpoints.Any(endpoint => !IPAddress.IsLoopback(endpoint.Address)))
            throw new InvalidOperationException("Orbit__Dns__Listen 使用本机以外的地址时须同时设置 Orbit__AllowRemote=true。");
        return endpoints;
    }

    private static CachePolicy ReadCachePolicy(IConfigurationSection section)
    {
        var megabytes = section.GetValue("ReadCacheMb", 64);
        if (megabytes is < 0 or > 4096) throw new InvalidOperationException("Orbit__ReadCacheMb 须为 0 到 4096。");
        return new(megabytes * 1024L * 1024);
    }

    private static TrafficLimits ReadLimits(IConfigurationSection section) => new TrafficLimits
    {
        Mode = section.GetValue("Mode", TrafficMode.Off),
        Connections = section.GetValue("Connections", 0),
        ConnectionsPerIp = section.GetValue("ConnectionsPerIp", 0),
        ReadsPerSecond = section.GetValue("ReadsPerSecond", 0),
        RegistrationsPerSecond = section.GetValue("RegistrationsPerSecond", 0),
        ManagementPerSecond = section.GetValue("ManagementPerSecond", 0),
        RequestsPerIpPerSecond = section.GetValue("RequestsPerIpPerSecond", 0)
    }.Check();

    // 拒绝全网段、10.1 一类的缩写地址和 10.0.0.5/8 一类的主机地址，避免信任范围超出管理员的本意。
    private static IPNetwork[] ReadProxies(string? value) => Items(value)
        .Select(item =>
        {
            var parts = item.Split('/', 2);
            if (IPAddress.TryParse(parts[0], out var ip) && (parts[0].Contains(':') || parts[0] == ip.ToString()))
            {
                if (parts.Length == 1) return new IPNetwork(ip, ip.GetAddressBytes().Length * 8);
                // 框架会把主机地址归整为网段起点，须与原值比较。
                if (IPNetwork.TryParse(item, out var network) && network.PrefixLength > 0 &&
                    network.BaseAddress.Equals(ip)) return network;
            }
            throw new InvalidOperationException("Orbit__TrustedProxies 须为逗号分隔的 IP 地址或 CIDR 网段，网段须从首个地址开始且不能覆盖全部地址。");
        }).ToArray();

    /// <summary>节点配置和请求中的服务端集群选择使用相同的标识规则。</summary>
    public static string CheckId(string id) => id.Length is > 0 and <= 100 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? id : throw Fault.Invalid("集群与节点 ID 只能包含字母、数字、点、下划线和连字符，最长 100 字符。");
}
