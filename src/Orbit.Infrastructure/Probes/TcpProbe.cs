using System.Net;
using System.Net.Sockets;
using Orbit.Application.Naming;

namespace Orbit.Infrastructure.Probes;

/// <summary>能建立 TCP 连接即为正常，不发送数据。适合 Redis、消息队列等没有 HTTP 健康端点的程序。</summary>
public sealed class TcpProbe(IPEndPoint endpoint) : IEndpointProbe
{
    /// <inheritdoc/>
    public async Task<string?> Check(CancellationToken cancel)
    {
        using var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endpoint, cancel);
            return null;
        }
        catch (SocketException) { return "无法连接"; }
    }
}
