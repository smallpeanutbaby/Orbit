using System.Collections.Concurrent;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Orbit.GatewayTests;

/// <summary>用一个真实的本机服务扮演多个实例。通过连接回调区分地址，模拟拒绝连接和断电。</summary>
internal sealed class Instances : IAsyncDisposable
{
    private readonly WebApplication _app;

    /// <summary>网关尝试建立的连接，按先后顺序记录 IP。</summary>
    internal ConcurrentQueue<string> Connects { get; } = [];
    private readonly ConcurrentDictionary<string, bool> _crashed = [];
    private readonly ConcurrentBag<(string Ip, Stream Stream)> _open = [];

    /// <summary>连接没有任何响应的 IP，相当于机器断电。</summary>
    internal ConcurrentDictionary<string, bool> Silent { get; } = [];

    private Instances(WebApplication app) => _app = app;

    /// <summary>模拟进程崩溃，断开已有连接并拒绝新连接。</summary>
    internal void Crash(params string[] ips)
    {
        foreach (var ip in ips) _crashed[ip] = true;
        foreach (var item in _open.Where(item => ips.Contains(item.Ip))) item.Stream.Dispose();
    }

    /// <summary>模拟全部进程重新启动。</summary>
    internal void Restart() => _crashed.Clear();

    /// <summary>业务服务返回收到的主机、方法和正文，用来确认请求完整送达了哪个实例。</summary>
    internal static async Task<Instances> StartAsync()
    {
        var app = Create();
        app.Run(async context =>
        {
            using var body = new StreamReader(context.Request.Body);
            await context.Response.WriteAsync($"{context.Request.Host.Host} {context.Request.Method} {await body.ReadToEndAsync()}");
        });
        await app.StartAsync();
        return new(app);
    }

    /// <summary>监听随机回环端口，不输出日志。</summary>
    internal static WebApplication Create(Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        configure?.Invoke(builder);
        return builder.Build();
    }

    /// <summary>设为网关连接处理器的 ConnectCallback。</summary>
    internal async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var ip = context.DnsEndPoint.Host;
        Connects.Enqueue(ip);
        if (Silent.ContainsKey(ip)) await Task.Delay(Timeout.Infinite, ct);
        if (_crashed.ContainsKey(ip)) throw new SocketException((int)SocketError.ConnectionRefused);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync("127.0.0.1", new Uri(_app.Urls.Single()).Port, ct);
            var stream = new NetworkStream(socket, ownsSocket: true);
            _open.Add((ip, stream));
            return stream;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
