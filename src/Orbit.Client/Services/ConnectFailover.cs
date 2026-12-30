using System.Net;

namespace Orbit.Client.Services;

/// <summary>实例无法连接时换一个实例发送同一请求。HttpClient 和网关适配包共用这套规则。</summary>
public static class ConnectFailover
{
    private const int MaxAttempts = 3;

    /// <summary>发送请求。只有连接没有建立时才重试，此时请求尚未发出，任何方法都可以安全地换一个实例。</summary>
    /// <param name="request">地址已指向所选实例的请求。重试时只替换其中的主机和端口。</param>
    /// <param name="send">实际发送请求的方法。</param>
    /// <param name="failed">每次连接失败时调用，参数为无法连接的实例。</param>
    /// <param name="next">选择替补实例，参数为本次请求已经失败的全部实例。没有其他实例时返回 null。</param>
    /// <param name="ct">取消后不再重试。</param>
    public static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        Action<IPEndPoint> failed, Func<IReadOnlyList<IPEndPoint>, ValueTask<IPEndPoint?>> next, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(failed);
        ArgumentNullException.ThrowIfNull(next);
        List<IPEndPoint>? tried = null;
        while (true)
        {
            try
            {
                return await send(request, ct).ConfigureAwait(false);
            }
            // 主机不是 IP 时，请求没有发往 Orbit 中的实例。
            catch (Exception ex) when (IsConnectFailure(ex, ct) && request.RequestUri is { } uri &&
                                       IPAddress.TryParse(uri.IdnHost, out var ip))
            {
                (tried ??= []).Add(new(ip, uri.Port));
                failed(tried[^1]);
                if (tried.Count == MaxAttempts) throw;
                var other = await next(tried).ConfigureAwait(false);
                if (other is null || tried.Contains(other)) throw;
                request.RequestUri = new UriBuilder(uri) { Host = other.Address.ToString(), Port = other.Port }.Uri;
            }
        }
    }

    // 连接超时表现为带 TimeoutException 的取消异常。调用方取消或整体超时会使 ct 进入取消状态，不能重试。
    private static bool IsConnectFailure(Exception error, CancellationToken ct) => !ct.IsCancellationRequested &&
        error is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError }
            or OperationCanceledException { InnerException: TimeoutException };
}
