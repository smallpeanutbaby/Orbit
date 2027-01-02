using System.Net;
using System.Net.Sockets;
using Orbit.Application.Dns;
using Orbit.Application.Operations;

namespace Orbit.Dns;

/// <summary>通过 UDP 和 TCP 答复服务地址的 DNS 查询。只答复设置的后缀，不向其他服务器转发。</summary>
internal sealed class DnsWorker(ServerOptions settings, DnsResolver resolver, TrafficControl traffic, RuntimeMetrics metrics,
    ILogger<DnsWorker> log) : BackgroundService
{
    // 超出后不再答复，解析器会改用其他服务器。正常情况下每次查询只需要几毫秒。
    private const int MaxPending = 1000;
    private const int MaxConnections = 200;
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ErrorInterval = TimeSpan.FromSeconds(30);

    /// <summary>指标中的结果分类。</summary>
    internal static readonly string[] Results = ["answered", "empty", "unknown", "refused", "invalid", "failed", "dropped"];

    private readonly SemaphoreSlim _pending = new(MaxPending);
    private readonly SemaphoreSlim _connections = new(MaxConnections);
    private readonly List<Socket> _sockets = [];
    private long _lastError = Environment.TickCount64 - (long)ErrorInterval.TotalMilliseconds;

    /// <summary>先占用全部端口。端口不可用时启动失败，避免节点看似正常却没有答复。</summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var endpoint in settings.DnsEndpoints)
        {
            try
            {
                Bind(endpoint, SocketType.Dgram, ProtocolType.Udp);
                Bind(endpoint, SocketType.Stream, ProtocolType.Tcp).Listen();
            }
            catch (SocketException error)
            {
                throw new InvalidOperationException($"DNS 服务无法监听 {endpoint}：{error.Message}。请检查端口是否被占用，以及是否有权限使用 1024 以下的端口。", error);
            }
        }
        log.LogInformation("DNS 服务已启动：{Endpoints}，后缀 {Suffix}，命名空间 {Namespaces}",
            string.Join('、', settings.DnsEndpoints.Select(item => item.ToString())), settings.Dns.Suffix, string.Join('、', settings.Dns.Namespaces));
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(_sockets.Select(socket =>
        socket.SocketType == SocketType.Dgram ? Receive(socket, stoppingToken) : Accept(socket, stoppingToken)));

    /// <inheritdoc />
    public override void Dispose()
    {
        foreach (var socket in _sockets) socket.Dispose();
        base.Dispose();
    }

    private Socket Bind(IPEndPoint endpoint, SocketType type, ProtocolType protocol)
    {
        var socket = new Socket(endpoint.AddressFamily, type, protocol);
        _sockets.Add(socket);
        // 监听 [::] 时同时接受 IPv4。
        if (endpoint.Address.Equals(IPAddress.IPv6Any)) socket.DualMode = true;
        socket.Bind(endpoint);
        return socket;
    }

    private async Task Receive(Socket socket, CancellationToken stop)
    {
        var buffer = new byte[4096];
        EndPoint any = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var received = await socket.ReceiveFromAsync(buffer, any, stop);
                if (DnsQuery.Read(buffer.AsSpan(0, received.ReceivedBytes)) is not { } query) continue;
                if (_pending.Wait(0, CancellationToken.None)) _ = Reply(socket, (IPEndPoint)received.RemoteEndPoint, query, stop);
                else metrics.Count("dns_dropped");
            }
            catch (OperationCanceledException) { return; }
            catch (SocketException)
            {
                // 对方提前关闭端口时，Windows 在下一次接收时报告错误，不影响后续查询。稍候是为了避免持续出错时占满处理器。
                await Task.Delay(1, CancellationToken.None);
            }
        }
    }

    private async Task Reply(Socket socket, IPEndPoint source, DnsQuery query, CancellationToken stop)
    {
        try
        {
            await socket.SendToAsync(await Answer(query, source.Address, Math.Min(query.PayloadLimit, DnsWriter.MaxDatagram), stop), source, stop);
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // 正在停止，或者对方已经离开。
        }
        finally { _pending.Release(); }
    }

    private async Task Accept(Socket listener, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptAsync(stop);
                if (_connections.Wait(0, CancellationToken.None)) _ = Serve(client, stop);
                else
                {
                    metrics.Count("dns_dropped");
                    client.Dispose();
                }
            }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { await Task.Delay(1, CancellationToken.None); }
        }
    }

    // 每个请求和答复之前为两字节的长度。同一条连接可以连续查询，空闲后关闭。
    private async Task Serve(Socket client, CancellationToken stop)
    {
        try
        {
            await using var stream = new NetworkStream(client, ownsSocket: true);
            var source = ((IPEndPoint)client.RemoteEndPoint!).Address;
            var head = new byte[2];
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
                idle.CancelAfter(Idle);
                await stream.ReadExactlyAsync(head, idle.Token);
                var body = new byte[head[0] << 8 | head[1]];
                await stream.ReadExactlyAsync(body, idle.Token);
                if (DnsQuery.Read(body) is not { } query) return;
                var reply = await Answer(query, source, ushort.MaxValue, idle.Token);
                await stream.WriteAsync((byte[])[(byte)(reply.Length >> 8), (byte)reply.Length, .. reply], idle.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // 对方已经关闭连接、空闲过久或正在停止。
        }
        finally { _connections.Release(); }
    }

    private async Task<byte[]> Answer(DnsQuery query, IPAddress source, int limit, CancellationToken stop)
    {
        DnsReply reply;
        try
        {
            var text = (source.IsIPv4MappedToIPv6 ? source.MapToIPv4() : source).ToString();
            reply = traffic.Enter(TrafficKind.Reads, text) is null ? await resolver.Resolve(query, stop) : DnsReply.Of(DnsCode.Refused);
        }
        catch (Exception error) when (!stop.IsCancellationRequested)
        {
            reply = DnsReply.Of(DnsCode.ServerFailure);
            Warn(error);
        }
        metrics.Count("dns_" + reply.Code switch
        {
            DnsCode.NoError => reply.Answers.Count > 0 ? "answered" : "empty",
            DnsCode.NameError => "unknown",
            DnsCode.Refused => "refused",
            DnsCode.ServerFailure => "failed",
            _ => "invalid"
        });
        return DnsWriter.Write(query, reply, settings.Dns.TtlSeconds, limit);
    }

    // 数据库中断时每次查询都会失败，只定期记录一次。
    private void Warn(Exception error)
    {
        var (now, last) = (Environment.TickCount64, Interlocked.Read(ref _lastError));
        if (now - last >= ErrorInterval.TotalMilliseconds && Interlocked.CompareExchange(ref _lastError, now, last) == last)
            log.LogWarning("无法答复 DNS 查询：{Reason}", error.Message);
    }
}
