using IPNetwork = System.Net.IPNetwork;
using Microsoft.AspNetCore.HttpOverrides;

namespace Orbit.Http;

/// <summary>还原反向代理之前的访问来源，供同源校验、登录限流和 Cookie 的 Secure 属性共同使用。</summary>
internal static class TrustedProxyExtensions
{
    /// <summary>只采用已登记代理提交的来源地址和协议。未登记时忽略所有转发头，Host 始终由代理原样传递。</summary>
    internal static void UseTrustedProxies(this IApplicationBuilder app, IReadOnlyList<IPNetwork> proxies)
    {
        if (proxies.Count == 0) return;
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            // 从最近的代理向前逐级核对，遇到首个未登记的地址即停止，客户端自行填写的部分不会生效。
            ForwardLimit = null
        };
        // 框架默认信任回环地址，清除后只以显式登记的网段为准。
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var proxy in proxies) options.KnownIPNetworks.Add(proxy);
        app.UseForwardedHeaders(options);
    }
}
