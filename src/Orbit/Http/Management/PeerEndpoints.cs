using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Orbit.Application.Outage;

namespace Orbit.Http.Management;

/// <summary>接收同一集群其他节点的消息。不使用账号认证，只接受用双方启动标识签名的请求。</summary>
internal static class PeerEndpoints
{
    internal static void MapPeers(this IEndpointRouteBuilder app) =>
        app.MapPost(PeerClient.Path, Receive).WithMetadata(new PublicOperation(), TrafficClass.Exempt);

    private static async Task<IResult> Receive(HttpRequest request, RegistryOutage outage, CancellationToken ct)
    {
        var headers = request.Headers;
        var digest = headers[PeerSignature.DigestHeader].ToString();
        if (!long.TryParse(headers[PeerSignature.SequenceHeader], out var sequence) ||
            outage.Pair(headers[PeerSignature.NodeHeader].ToString()) is not var (self, peer) ||
            !PeerSignature.Matches(PeerSignature.Sign(peer, self, false, sequence, digest), headers[PeerSignature.SignatureHeader]))
            throw Rejected();
        // 确认来自集群内的节点之后，才放宽正文的大小限制。
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = PeerClient.MaxBytes;
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, ct);
        var body = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        if (PeerSignature.Digest(body.Span) != digest) throw Rejected();
        var message = JsonSerializer.Deserialize<PeerMessage>(body.Span, PeerClient.Json)!;
        if (message.From != peer.NodeId || message.To != self.NodeId || message.ClusterId != self.ClusterId || message.Sequence != sequence ||
            await outage.Receive(message, ct) is not { } reply) throw Rejected();
        var content = JsonSerializer.SerializeToUtf8Bytes(reply, PeerClient.Json);
        request.HttpContext.Response.Headers[PeerSignature.SignatureHeader] =
            PeerSignature.Sign(self, peer, true, sequence, PeerSignature.Digest(content));
        return Results.Bytes(content, "application/json");
    }

    private static ApiError Rejected() => new(ApiErrorCode.PermissionDenied, "只接受同一集群在线节点的消息。");
}
