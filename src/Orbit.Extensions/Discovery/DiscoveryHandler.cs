using Orbit.Client.Services;

namespace Orbit.Extensions.Discovery;

/// <summary>把发往服务名的请求改为发往一个可用实例，其他主机的请求原样发送。</summary>
internal sealed class DiscoveryHandler(ServiceSelector selector, string host) : DelegatingHandler
{
    private const int MaxAttempts = 3;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } original ||
            !original.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
            return await base.SendAsync(request, ct).ConfigureAwait(false);

        var originalHost = request.Headers.Host;
        // 证书签发给服务名，不会签发给实例 IP。调用方指定了 Host 时以其为准。
        if (original.Scheme == Uri.UriSchemeHttps) request.Headers.Host ??= original.IdnHost;
        var tried = new HashSet<ServiceEndpoint>();
        try
        {
            var endpoint = await selector.SelectAsync(ct).ConfigureAwait(false);
            while (true)
            {
                tried.Add(endpoint);
                request.RequestUri = new UriBuilder(original)
                {
                    Host = endpoint.Address.Address.ToString(),
                    Port = endpoint.Address.Port
                }.Uri;
                try
                {
                    return await base.SendAsync(request, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsConnectFailure(ex, ct))
                {
                    selector.ReportFailure(endpoint);
                    if (tried.Count == MaxAttempts) throw;
                    // 连接没有建立，请求尚未发出，任何方法都可以安全地换一个实例。没有其他实例时不再重复尝试。
                    endpoint = await selector.SelectAsync(ct).ConfigureAwait(false);
                    if (tried.Contains(endpoint)) throw;
                }
            }
        }
        finally
        {
            // 外层的重试策略会复用同一请求，恢复服务名后才能重新选择实例。
            (request.RequestUri, request.Headers.Host) = (original, originalHost);
        }
    }

    // 连接超时表现为带 TimeoutException 的取消异常。调用方取消或整体超时会使 ct 进入取消状态，不能重试。
    private static bool IsConnectFailure(Exception error, CancellationToken ct) => !ct.IsCancellationRequested &&
        error is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError }
            or OperationCanceledException { InnerException: TimeoutException };
}
