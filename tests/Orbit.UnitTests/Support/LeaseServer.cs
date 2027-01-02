using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading.Channels;
using System.Web;

namespace Orbit.UnitTests.Support;

/// <summary>内存中只有一个临时实例的注册中心。每次注册换一个代次，续约间隔足够长，用例中出现的续约都由连接触发。</summary>
internal sealed class LeaseServer : HttpMessageHandler
{
    private readonly Lock _gate = new();
    private Channel<string> _frames = Channel.CreateUnbounded<string>();
    private string? _generation;

    /// <summary>依次记录 register、renew、remove，以及 connect 和它使用的代次。</summary>
    internal ConcurrentQueue<string> Calls { get; } = [];

    /// <summary>连接接口返回的状态码和错误码。默认接受连接。</summary>
    internal (HttpStatusCode Status, string Code) Refusal { get; set; } = (HttpStatusCode.OK, "");

    /// <summary>为真时续约返回 409，表示地址已经由其他进程使用。</summary>
    internal volatile bool Taken;

    /// <summary>目前打开的连接数。</summary>
    internal int Open => Volatile.Read(ref _open);

    private int _open;

    internal string Generation
    {
        get { lock (_gate) return _generation!; }
    }

    internal void Expire()
    {
        lock (_gate) _generation = null;
    }

    internal void Disconnect() => Finish(null);

    internal void Move() => Finish("retry: 0\nevent: ping\ndata: {}\n\n");

    internal Task Until(string call, int count = 1) => Until(() => Calls.Count(item => item == call) >= count);

    internal static async Task Until(Func<bool> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!check()) await Task.Delay(10, limit.Token);
    }

    private void Finish(string? last)
    {
        lock (_gate)
        {
            if (last is not null) _frames.Writer.TryWrite(last);
            _frames.Writer.TryComplete();
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(Reply(request));
    }

    private HttpResponseMessage Reply(HttpRequestMessage request)
    {
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/api/v1/instances/connection":
                Calls.Enqueue("connect " + HttpUtility.ParseQueryString(request.RequestUri.Query)["registration"]);
                return Refusal.Status == HttpStatusCode.OK ? Connection() : Json(Refusal.Status, $$"""{"code":"{{Refusal.Code}}"}""");
            case "/api/v1/instances/heartbeat":
                Calls.Enqueue("renew");
                if (Taken) return Json(HttpStatusCode.Conflict, """{"code":"instance_changed"}""");
                return _generation is null
                    ? Json(HttpStatusCode.NotFound, """{"code":"instance_not_found"}""")
                    : Json(HttpStatusCode.OK, """{"intervalMs":60000}""");
            default:
                if (request.Method == HttpMethod.Delete)
                {
                    Calls.Enqueue("remove");
                    return new(HttpStatusCode.NoContent);
                }
                if (request.Method == HttpMethod.Post)
                {
                    Calls.Enqueue("register");
                    _generation = Guid.NewGuid().ToString("N");
                }
                return Json(HttpStatusCode.OK, $$$"""
                    {"namespaceId":"public","service":"orders","group":"DEFAULT_GROUP","zone":"DEFAULT","ip":"127.0.0.1","port":8080,
                     "weight":1,"enabled":true,"ephemeral":true,"healthy":true,"metadata":{"orbit.registration":"{{{_generation}}}"},
                     "lastBeat":1,"stateTag":"{{{_generation}}}"}
                    """);
        }
    }

    private HttpResponseMessage Connection()
    {
        _frames = Channel.CreateUnbounded<string>();
        _frames.Writer.TryWrite("event: ping\ndata: {}\n\n");
        Interlocked.Increment(ref _open);
        var content = new StreamContent(new FrameStream(_frames.Reader, () => Interlocked.Decrement(ref _open)));
        content.Headers.ContentType = new("text/event-stream");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };
}
