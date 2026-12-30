using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace Orbit.Yarp;

/// <summary>缩短 Orbit 集群建立连接的时限。机器断电或网络中断时没有任何响应，要等超时才能换实例。</summary>
/// <remarks>YARP 默认等待 15 秒，往往已经超过调用方的时限。应用通过 ConfigureHttpClient 定制连接时不使用此类。</remarks>
internal sealed class OrbitHttpClientFactory(ILogger<ForwarderHttpClientFactory> logger,
    IEnumerable<IProxyConfigProvider> sources) : ForwarderHttpClientFactory(logger)
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    private readonly HashSet<string> _clusters = sources.OfType<OrbitClusterSource>()
        .Select(source => source.ClusterId).ToHashSet(StringComparer.OrdinalIgnoreCase);

    protected override void ConfigureHandler(ForwarderHttpClientContext context, SocketsHttpHandler handler)
    {
        base.ConfigureHandler(context, handler);
        if (_clusters.Contains(context.ClusterId)) handler.ConnectTimeout = ConnectTimeout;
    }
}
