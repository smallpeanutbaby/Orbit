using Orbit.Application.Naming;

namespace Orbit.Infrastructure.Probes;

/// <summary>发送 GET，2xx 为正常。只看响应头，不跟随重定向，避免健康端点把请求转发给其他主机。</summary>
public sealed class HttpProbe(Uri endpoint) : IEndpointProbe
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <inheritdoc/>
    public async Task<string?> Check(CancellationToken cancel)
    {
        try
        {
            using var response = await Client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, cancel);
            return response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}";
        }
        catch (HttpRequestException error)
        {
            return error.HttpRequestError == HttpRequestError.SecureConnectionError ? "证书无效或 TLS 握手失败" : "无法连接";
        }
    }
}
