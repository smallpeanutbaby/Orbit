using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orbit.Client.Services;
using Orbit.Extensions.Registration;

namespace Orbit.Extensions;

/// <summary>为已连接 Orbit 的宿主添加配置源和实例注册。</summary>
public sealed class OrbitBuilder
{
    private readonly IHostApplicationBuilder _host;
    private readonly OrbitSession _session;
    private readonly OrbitOptions _options;

    internal OrbitBuilder(IHostApplicationBuilder host, OrbitSession session, OrbitOptions options) =>
        (_host, _session, _options) = (host, session, options);

    /// <summary>立即读取一项配置并合并到 IConfiguration，之后自动应用新版本。后添加的优先级更高。</summary>
    /// <remarks>新版本会让已绑定的选项无法创建或校验失败时，保留当前值并记录错误。</remarks>
    /// <param name="key">配置键名。按服务端记录的格式解析，与键名后缀无关。</param>
    /// <param name="optional">允许配置不存在或启动时暂不可用。默认缺失时终止启动。</param>
    /// <param name="section">把全部键放到指定的配置节下。</param>
    /// <param name="group">分组，省略时使用连接设置中的默认值。</param>
    /// <param name="namespaceId">命名空间，省略时使用连接设置中的默认值。</param>
    /// <exception cref="InvalidOperationException">必需配置缺失、无权限或无法读取。</exception>
    public OrbitBuilder AddConfig(string key, bool optional = false, string? section = null,
        string? group = null, string? namespaceId = null)
    {
        _host.Configuration.AddOrbit(_session.Client,
            new(key, namespaceId ?? _options.NamespaceId, group ?? _options.Group), optional, section, _session.Logger, _session.Probe);
        return this;
    }

    /// <summary>宿主开始接收请求后注册当前进程，停止接收请求前注销。连接失败时在后台重试，不阻塞启动。</summary>
    /// <param name="service">服务名。</param>
    /// <param name="port">其他服务访问本进程的端口。</param>
    /// <param name="ip">其他服务访问本进程的 IP。省略时取本机连接 Orbit 使用的地址，端口映射或 NAT 环境须明确指定。</param>
    /// <param name="zone">实例所在的可用区。</param>
    /// <param name="group">分组，省略时使用连接设置中的默认值。</param>
    /// <param name="settings">权重、启用状态、业务元数据，以及是否在连接断开后立即移除。只支持临时实例。</param>
    public OrbitBuilder AddRegistration(string service, int port, string? ip = null, string zone = "DEFAULT",
        string? group = null, InstanceSettings? settings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        ArgumentException.ThrowIfNullOrWhiteSpace(zone);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (ip is not null && !IPAddress.TryParse(ip, out _)) throw new ArgumentException("请提供有效的 IP 地址。", nameof(ip));
        if (settings?.Ephemeral is false) throw new ArgumentException("只能自动注册临时实例。", nameof(settings));

        var key = new InstanceKey(service, ip ?? "", port, _options.NamespaceId, group ?? _options.Group, zone);
        // AddHostedService 会按类型去重。同一进程可能用不同端口注册多个服务，因此直接追加。
        _host.Services.AddSingleton<IHostedService>(services => new RegistrationWorker(_session.Client,
            _options.Endpoints.ToArray(), key, settings, services.GetRequiredService<ILogger<RegistrationWorker>>()));
        return this;
    }
}
