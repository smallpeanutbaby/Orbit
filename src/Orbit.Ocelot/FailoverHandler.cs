using Orbit.Client.Services;

namespace Orbit.Ocelot;

/// <summary>实例无法连接时换一个实例发送，客户端不会收到 502。位于 Ocelot 处理链的最内层，每条路由一个。</summary>
internal sealed class FailoverHandler(OrbitDiscoveryProvider provider) : DelegatingHandler
{
    private readonly Lock _gate = new();
    private volatile bool _ready;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!_ready) LimitConnectTime();
        return ConnectFailover.SendAsync(request, base.SendAsync, provider.ReportFailure,
            tried => new(provider.Pick(tried)), cancellationToken);
    }

    // Ocelot 默认没有连接时限，机器断电时请求会一直等到路由超时。处理器发出第一个请求后不能再修改。
    private void LimitConnectTime()
    {
        lock (_gate)
        {
            if (!_ready && InnerHandler is SocketsHttpHandler sockets && sockets.ConnectTimeout == Timeout.InfiniteTimeSpan)
                sockets.ConnectTimeout = TimeSpan.FromSeconds(3);
            _ready = true;
        }
    }
}
