using System.Net;

namespace Orbit.Client.Services;

/// <summary>一个可以直接连接的实例地址。</summary>
/// <param name="Address">业务 IP 和端口。</param>
/// <param name="Weight">流量权重，始终为正数。</param>
public sealed record ServiceEndpoint(IPEndPoint Address, double Weight);
