using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Client;
using Orbit.Client.Configuration;
using Orbit.Extensions.Configuration;
using Orbit.Extensions.Discovery;

namespace Orbit.Extensions;

/// <summary>把 Orbit 接入 .NET 通用宿主，或单独作为一个配置源使用。</summary>
public static class OrbitHostingExtensions
{
    /// <summary>读取 OrbitClient 配置节并注册单例 <see cref="OrbitClient"/>，每个宿主调用一次。</summary>
    /// <param name="builder">WebApplicationBuilder 或 HostApplicationBuilder。</param>
    /// <param name="configure">在配置节之后执行，可覆盖其中的值。</param>
    /// <returns>用于继续添加配置和实例注册的构建器。</returns>
    /// <exception cref="InvalidOperationException">没有配置地址，或容器中已有 OrbitClient。</exception>
    public static OrbitBuilder AddOrbit(this IHostApplicationBuilder builder, Action<OrbitOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.Services.Any(entry => entry.ServiceType == typeof(OrbitClient)))
            throw new InvalidOperationException("容器中已有 OrbitClient，每个宿主只能调用一次 AddOrbit。");

        var options = new OrbitOptions();
        builder.Configuration.GetSection(OrbitOptions.SectionName).Bind(options);
        configure?.Invoke(options);
        var session = new OrbitSession(options);

        // 通过工厂注册，容器才会在宿主退出时释放连接。
        builder.Services.AddSingleton(services =>
        {
            session.Logger.Attach(services.GetRequiredService<ILogger<OrbitClient>>());
            session.Probe.Attach(services, builder.Services);
            return session;
        });
        builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredService<OrbitSession>());
        builder.Services.AddSingleton(services => services.GetRequiredService<OrbitSession>().Client);
        builder.Services.AddSingleton(services => new SelectorCache(services.GetRequiredService<OrbitClient>(), options));
        return new(builder, session, options);
    }

    /// <summary>让 HttpClient 直接用服务名发送请求，例如 http://orders/api。每次请求按权重选择一个可用实例。</summary>
    /// <remarks>主机名等于服务名的请求才会改写，其他地址原样发送。连接建立失败时最多换两个实例重试。
    /// 与 Orbit 断线时沿用最后收到的列表。</remarks>
    /// <param name="builder">AddHttpClient 返回的构建器。同一宿主须调用 AddOrbit。</param>
    /// <param name="service">服务名，须能用作主机名。没有设置 BaseAddress 时自动使用 http://服务名/。</param>
    /// <param name="group">分组，省略时使用连接设置中的默认值。</param>
    /// <param name="namespaceId">命名空间，省略时使用连接设置中的默认值。</param>
    /// <param name="zones">允许的可用区，省略时使用全部可用区。</param>
    public static IHttpClientBuilder AddOrbitDiscovery(this IHttpClientBuilder builder, string service,
        string? group = null, string? namespaceId = null, IEnumerable<string>? zones = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        if (!Uri.TryCreate($"http://{service}/", UriKind.Absolute, out var address) ||
            !address.Host.Equals(service, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"服务名 {service} 不能用作主机名，请改用 ServiceSelector 选择实例。", nameof(service));

        var areas = zones?.ToArray();
        builder.ConfigureHttpClient(http => http.BaseAddress ??= address);
        // 默认没有连接时限，机器断电时请求会一直等到整体超时。只补充缺省值，不覆盖调用方的设置。
        builder.ConfigurePrimaryHttpMessageHandler((handler, _) =>
        {
            if (handler is SocketsHttpHandler sockets && sockets.ConnectTimeout == Timeout.InfiniteTimeSpan)
                sockets.ConnectTimeout = TimeSpan.FromSeconds(3);
        });
        return builder.AddHttpMessageHandler(services => new DiscoveryHandler(
            (services.GetService<SelectorCache>() ?? throw new InvalidOperationException("请先调用 builder.AddOrbit()。"))
            .Get(service, group, namespaceId, areas), address.Host));
    }

    /// <summary>使用现有客户端添加一个随 Orbit 更新的配置源，适合不使用通用宿主的程序。</summary>
    /// <param name="configuration">后添加的配置源优先级更高。</param>
    /// <param name="client">由调用方管理的客户端，生命周期不能短于配置对象。</param>
    /// <param name="key">要读取的配置。</param>
    /// <param name="optional">允许配置不存在或启动时暂不可用，之后出现时自动生效。</param>
    /// <param name="section">把全部键放到指定的配置节下。</param>
    /// <param name="logger">记录更新、降级和订阅中断，不包含正文。</param>
    public static IConfigurationBuilder AddOrbit(this IConfigurationBuilder configuration, OrbitClient client,
        ConfigKey key, bool optional = false, string? section = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(key);
        return configuration.AddOrbit(client, key, optional, section, logger ?? NullLogger.Instance, null);
    }

    internal static IConfigurationBuilder AddOrbit(this IConfigurationBuilder configuration, OrbitClient client,
        ConfigKey key, bool optional, string? section, ILogger logger, OptionsProbe? probe)
    {
        if (section is not null) ArgumentException.ThrowIfNullOrWhiteSpace(section);
        return configuration.Add(new OrbitConfigurationSource(client, key, optional, section, logger, probe));
    }
}
