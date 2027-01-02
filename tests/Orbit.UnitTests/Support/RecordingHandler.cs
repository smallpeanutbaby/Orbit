using System.Globalization;
using System.Net;
using System.Text;

namespace Orbit.UnitTests.Support;

/// <summary>按调用序号返回指定 HTTP 响应或抛出异常，所有请求均在内存中完成。</summary>
internal sealed class RecordingHandler(Func<int, HttpStatusCode> reply) : HttpMessageHandler
{
    internal List<RecordedRequest> Calls { get; } = [];

    // 独立指定每轮响应正文，以便在同一用例里模拟不同节点或先发布再删除的过程。
    internal Func<int, string> JsonBody { get; init; } = _ => "{}";

    /// <summary>按调用序号附加服务端副本的时间，空值表示读到当前数据。</summary>
    internal Func<int, DateTimeOffset?> CapturedAt { get; init; } = _ => null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Calls.Add(new(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body,
            request.Content?.Headers.ContentType?.MediaType, request.Headers.CacheControl?.ToString()));
        var status = reply(Calls.Count);
        var response = new HttpResponseMessage(status);
        if (status != HttpStatusCode.NoContent)
            response.Content = new StringContent(JsonBody(Calls.Count), Encoding.UTF8, "application/json");
        if (CapturedAt(Calls.Count) is { } time)
            response.Headers.Add("X-Orbit-Captured-At", time.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        return response;
    }
}
