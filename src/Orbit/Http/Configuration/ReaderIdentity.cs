using Orbit.Domain.Configuration;
using Orbit.Domain.Streaming;

namespace Orbit.Http.Configuration;

/// <summary>读取、长轮询和 SSE 用同一方式识别客户端，三者的灰度结果才会一致。</summary>
internal static class ReaderIdentity
{
    /// <summary>从查询串取得标识和标签。</summary>
    internal static ConfigReader Reader(this HttpRequest request) =>
        request.Reader(new StreamClient(null, request.Field("clientId")), ClientLabels.Parse(request.Field("labels")));

    /// <summary>来源地址取自连接。经过反向代理时，须登记可信代理才能得到客户端的地址。</summary>
    internal static ConfigReader Reader(this HttpRequest request, StreamClient client, ClientLabels labels) =>
        new(client.ClientId, request.HttpContext.Connection.RemoteIpAddress, labels);
}
