using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Client;
using Orbit.Client.Configuration;
using Orbit.Extensions.Configuration;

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
            return session;
        });
        builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredService<OrbitSession>());
        builder.Services.AddSingleton(services => services.GetRequiredService<OrbitSession>().Client);
        return new(builder, session, options);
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
        if (section is not null) ArgumentException.ThrowIfNullOrWhiteSpace(section);
        return configuration.Add(new OrbitConfigurationSource(client, key, optional, section,
            logger ?? NullLogger.Instance));
    }
}
