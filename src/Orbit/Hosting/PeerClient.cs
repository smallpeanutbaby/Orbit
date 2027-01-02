using System.Globalization;
using System.Net;
using System.Text.Json;
using Orbit.Application.Outage;
using Orbit.Domain.Clusters;

namespace Orbit.Hosting;

/// <summary>通过其他节点登记的地址直接发送消息，不经过负载均衡和代理。</summary>
internal sealed class PeerClient : IPeerLink, IDisposable
{
    /// <summary>接收消息的接口。</summary>
    internal const string Path = "/peer/registry";

    // 每条消息包含的变更数有限，单个实例的元数据不超过 16 KiB。
    internal const int MaxBytes = 32 * 1024 * 1024;

    /// <summary>双方使用相同的编码方式。</summary>
    internal static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(1),
        // 节点更换地址后重新解析域名。
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1024 * 1024 };

    /// <inheritdoc />
    public async Task<PeerReply> Send(Member self, Member peer, PeerMessage message, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        var digest = PeerSignature.Digest(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, peer.PeerAddress!.TrimEnd('/') + Path) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add(PeerSignature.NodeHeader, self.NodeId);
        request.Headers.Add(PeerSignature.SequenceHeader, message.Sequence.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(PeerSignature.DigestHeader, digest);
        request.Headers.Add(PeerSignature.SignatureHeader, PeerSignature.Sign(self, peer, false, message.Sequence, digest));
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"节点返回 HTTP {(int)response.StatusCode}，请检查节点地址。");
        var content = await response.Content.ReadAsByteArrayAsync(ct);
        var signature = response.Headers.TryGetValues(PeerSignature.SignatureHeader, out var values) ? values.First() : null;
        if (!PeerSignature.Matches(PeerSignature.Sign(peer, self, true, message.Sequence, PeerSignature.Digest(content)), signature))
            throw new HttpRequestException("回复的签名不正确，地址可能指向了其他节点。");
        return JsonSerializer.Deserialize<PeerReply>(content, Json)!;
    }

    public void Dispose() => _http.Dispose();
}
