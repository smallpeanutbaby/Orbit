using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Orbit.UnitTests.Support;

/// <summary>内存中的单键配置服务。支持读取、SSE 推送和断网，发布后由测试决定何时推送。</summary>
internal sealed class ConfigServer(string key = "orders") : HttpMessageHandler
{
    private readonly Lock _gate = new();
    private Channel<string> _frames = Channel.CreateUnbounded<string>();
    private (string Format, string Content, long Revision)? _current;

    internal ConcurrentQueue<RecordedRequest> Calls { get; } = [];
    internal volatile HttpStatusCode Status = HttpStatusCode.OK;
    internal volatile bool Offline;
    /// <summary>读取由服务端副本响应，推送不受影响。</summary>
    internal volatile bool Copied;
    internal int Reads => Calls.Count(call => call.Uri.AbsolutePath == "/api/v1/configs");
    internal int Streams => Calls.Count(call => call.Uri.AbsolutePath == "/api/v1/configs/stream");

    internal void Set(string format, string content, long revision)
    {
        lock (_gate) _current = (format, content, revision);
    }

    internal void Publish(string format, string content, long revision)
    {
        Set(format, content, revision);
        Push(revision);
    }

    internal void Delete()
    {
        lock (_gate) _current = null;
        Push(0);
    }

    private void Push(long revision) => _frames.Writer.TryWrite(Frame(revision));

    private string Frame(long revision) => "event: config\ndata: " + JsonSerializer.Serialize(new
    {
        namespaceId = "public", group = "DEFAULT_GROUP", key, revision, deleted = revision == 0
    }) + "\n\n";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls.Enqueue(new(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
            request.Content?.ReadAsStringAsync(ct).Result, null));
        if (Offline) throw new HttpRequestException("offline");
        if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent("{}") });
        // 先读标记再读内容。测试先改内容再取消标记，因此不会出现内容较旧却没有标记的响应。
        var copied = Copied;
        (string Format, string Content, long Revision)? current;
        lock (_gate) current = _current;
        return Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/identity" => Json(new { clusterId = "test", nodeId = "one", version = "test" }),
            "/api/v1/configs/stream" => Stream(current?.Revision ?? 0),
            _ when current is { } value => Mark(copied, Json(new
            {
                namespaceId = "public", group = "DEFAULT_GROUP", key,
                format = value.Format, content = value.Content, revision = value.Revision, modifiedAt = 1
            })),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
        });
    }

    private static HttpResponseMessage Mark(bool copied, HttpResponseMessage response)
    {
        if (copied) response.Headers.Add("X-Orbit-Captured-At", "1767225600000");
        return response;
    }

    private HttpResponseMessage Stream(long revision)
    {
        _frames = Channel.CreateUnbounded<string>();
        Push(revision);
        var content = new StreamContent(new FrameStream(_frames.Reader));
        content.Headers.ContentType = new("text/event-stream");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };
}
