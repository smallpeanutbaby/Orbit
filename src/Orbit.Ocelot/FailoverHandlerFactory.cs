using Ocelot.Configuration;
using Ocelot.Requester;

namespace Orbit.Ocelot;

/// <summary>为 Orbit 服务的路由追加换实例重试，保留 Ocelot 和应用自己的处理器。</summary>
/// <param name="inner">应用原有的处理器工厂。</param>
/// <param name="find">查找路由绑定的 Orbit 服务，不属于 Orbit 时返回 null。</param>
internal sealed class FailoverHandlerFactory(IDelegatingHandlerFactory inner,
    Func<DownstreamRoute, OrbitDiscoveryProvider?> find) : IDelegatingHandlerFactory
{
    /// <summary>列表按从外到内的顺序排列，追加在末尾的处理器直接连接实例。</summary>
    public List<DelegatingHandler> Get(DownstreamRoute route)
    {
        var handlers = inner.Get(route);
        if (find(route) is { } provider) handlers.Add(new FailoverHandler(provider));
        return handlers;
    }
}
