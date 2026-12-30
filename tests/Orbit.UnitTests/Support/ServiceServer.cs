using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Orbit.Client.Services;

namespace Orbit.UnitTests.Support;

/// <summary>内存中的单服务注册中心。支持 SSE 推送、断网和撤销授权，新连接立即收到当前列表。</summary>
internal sealed class ServiceServer : HttpMessageHandler
{
    private readonly Lock _gate = new();
    private Channel<string> _frames = Channel.CreateUnbounded<string>();
    private ServiceInstance[] _items = [];
    private volatile bool _offline;

    internal ConcurrentQueue<Uri> Calls { get; } = [];
    internal int Streams => Calls.Count(uri => uri.AbsolutePath == "/api/v1/services/stream");

    internal void Publish(params (string Ip, double Weight)[] items)
    {
        lock (_gate)
        {
            _items = items.Select(item => new ServiceInstance("public", "DEFAULT_GROUP", "orders", "DEFAULT", item.Ip, 8080,
                item.Weight, true, true, true, new Dictionary<string, string>(), 0, item.Ip + item.Weight)).ToArray();
            _frames.Writer.TryWrite(Frame());
        }
    }

    internal void Deny()
    {
        lock (_gate) _frames.Writer.TryWrite("event: denied\ndata: {}\n\n");
    }

    internal void Disconnect()
    {
        lock (_gate)
        {
            _offline = true;
            _frames.Writer.TryComplete();
        }
    }

    internal void Reconnect() => _offline = false;

    private string Frame() => "event: service\ndata: " + Body() + "\n\n";
    private string Body() => JsonSerializer.Serialize(new { items = _items }, JsonSerializerOptions.Web);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls.Enqueue(request.RequestUri!);
        if (_offline) throw new HttpRequestException(HttpRequestError.ConnectionError, "offline");
        lock (_gate)
        {
            return Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                "/api/v1/identity" => Json("""{"clusterId":"test","nodeId":"one","version":"test"}"""),
                "/api/v1/services/instances" => Json(Body()),
                "/api/v1/services/stream" => Stream(),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
            });
        }
    }

    private HttpResponseMessage Stream()
    {
        _frames = Channel.CreateUnbounded<string>();
        _frames.Writer.TryWrite(Frame());
        var content = new StreamContent(new FrameStream(_frames.Reader));
        content.Headers.ContentType = new("text/event-stream");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };
}
