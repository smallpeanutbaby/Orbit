using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Orbit.Client.Services;

namespace Orbit.GatewayTests;

/// <summary>两个网关测试共享的内存 SSE 连接，测试主动发送完整快照并统计对注册中心的请求次数。</summary>
internal sealed class ServiceFrames : HttpMessageHandler
{
    private volatile Pipe _pipe = new();
    private int _calls;
    internal int Calls => Volatile.Read(ref _calls);
    internal PipeWriter Writer => _pipe.Writer;

    /// <summary>断开当前连接。之后写入的帧由下一条连接接收。</summary>
    internal async Task DisconnectAsync()
    {
        var closed = _pipe;
        _pipe = new Pipe();
        await closed.Writer.CompleteAsync();
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        var content = new StreamContent(_pipe.Reader.AsStream());
        content.Headers.ContentType = new("text/event-stream");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    internal static string Frame(params string[] ips) => Frame(ips.Select(ip => (ip, 1d)).ToArray());

    internal static string Frame(params (string Ip, double Weight)[] instances)
    {
        var items = instances.Select(item => new ServiceInstance("public", "DEFAULT_GROUP", "orders", "default",
            item.Ip, 8080, item.Weight, true, true, false, new Dictionary<string, string>(), 0, item.Ip));
        return "event: service\ndata: " + JsonSerializer.Serialize(new { items }, JsonSerializerOptions.Web) + "\n\n";
    }

    internal async Task SendAsync(string frame, CancellationToken ct) =>
        await Writer.WriteAsync(Encoding.UTF8.GetBytes(frame), ct);
}
