using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Orbit.UnitTests.Support;

/// <summary>内存中的单键配置服务。支持读取、SSE 推送和断网，发布后由测试决定何时推送。</summary>
internal sealed class ConfigServer : HttpMessageHandler
{
    private readonly Lock _gate = new();
    private Channel<string> _frames = Channel.CreateUnbounded<string>();
    private (string Format, string Content, long Revision)? _current;

    internal ConcurrentQueue<RecordedRequest> Calls { get; } = [];
    internal volatile HttpStatusCode Status = HttpStatusCode.OK;
    internal volatile bool Offline;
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

    private static string Frame(long revision) => "event: config\ndata: " + JsonSerializer.Serialize(new
    {
        namespaceId = "public", group = "DEFAULT_GROUP", key = "orders", revision, deleted = revision == 0
    }) + "\n\n";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls.Enqueue(new(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
            request.Content?.ReadAsStringAsync(ct).Result, null));
        if (Offline) throw new HttpRequestException("offline");
        if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent("{}") });
        (string Format, string Content, long Revision)? current;
        lock (_gate) current = _current;
        return Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/identity" => Json(new { clusterId = "test", nodeId = "one", version = "test" }),
            "/api/v1/configs/stream" => Stream(current?.Revision ?? 0),
            _ when current is { } value => Json(new
            {
                namespaceId = "public", group = "DEFAULT_GROUP", key = "orders",
                format = value.Format, content = value.Content, revision = value.Revision, modifiedAt = 1
            }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
        });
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

    // 没有新帧时保持等待，与真实的长连接一致。
    private sealed class FrameStream(ChannelReader<string> frames) : Stream
    {
        private ReadOnlyMemory<byte> _rest;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_rest.IsEmpty) _rest = Encoding.UTF8.GetBytes(await frames.ReadAsync(ct));
            var size = Math.Min(buffer.Length, _rest.Length);
            _rest[..size].CopyTo(buffer);
            _rest = _rest[size..];
            return size;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
