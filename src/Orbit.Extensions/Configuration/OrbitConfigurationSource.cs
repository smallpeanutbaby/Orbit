using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orbit.Client;
using Orbit.Client.Configuration;

namespace Orbit.Extensions.Configuration;

/// <summary>一项 Orbit 配置对应一个配置源，由添加顺序决定优先级。没有使用通用宿主时，Probe 为 null。</summary>
internal sealed record OrbitConfigurationSource(OrbitClient Client, ConfigKey Key, bool Optional, string? Section,
    ILogger Logger, OptionsProbe? Probe = null) : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => new OrbitConfigurationProvider(this);
}
