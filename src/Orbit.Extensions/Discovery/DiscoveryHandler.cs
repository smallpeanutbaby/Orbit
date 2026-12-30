using Orbit.Client.Services;

namespace Orbit.Extensions.Discovery;

/// <summary>把发往服务名的请求改为发往一个可用实例，其他主机的请求原样发送。</summary>
internal sealed class DiscoveryHandler(ServiceSelector selector, string host) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } original ||
            !original.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
            return await base.SendAsync(request, ct).ConfigureAwait(false);

        var originalHost = request.Headers.Host;
        // 证书签发给服务名，不会签发给实例 IP。调用方指定了 Host 时以其为准。
        if (original.Scheme == Uri.UriSchemeHttps) request.Headers.Host ??= original.IdnHost;
        try
        {
            var endpoint = await selector.SelectAsync(ct).ConfigureAwait(false);
            request.RequestUri = new UriBuilder(original)
            {
                Host = endpoint.Address.Address.ToString(),
                Port = endpoint.Address.Port
            }.Uri;
            return await ConnectFailover.SendAsync(request, base.SendAsync, _ => selector.ReportFailure(endpoint),
                async _ => (endpoint = await selector.SelectAsync(ct).ConfigureAwait(false)).Address, ct).ConfigureAwait(false);
        }
        finally
        {
            // 外层的重试策略会复用同一请求，恢复服务名后才能重新选择实例。
            (request.RequestUri, request.Headers.Host) = (original, originalHost);
        }
    }
}
