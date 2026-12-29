using System.Text.Json;
using Orbit.Client.Configuration;
using Orbit.Client.Http;
using Orbit.Client.Services;

namespace Orbit.Client;

/// <summary>连接一个 Orbit 集群，服务发现和配置管理共用节点选择与身份验证。</summary>
public sealed class OrbitClient
{
    private readonly OrbitTransport _transport;

    /// <summary>服务注册、心跳、发现与管理。</summary>
    public ServiceClient Services { get; }

    /// <summary>按版本发布、读取、删除、查询历史和监听配置。</summary>
    public ConfigClient Configs { get; }

    /// <summary>创建长生命周期客户端。部署方负责保证地址来自同一个受信任集群。</summary>
    /// <param name="http">由调用方管理连接池和释放。请关闭自动重定向与额外重试，并设置单次超时。</param>
    /// <param name="endpoints">HTTP(S) 根地址，不能带凭据、子路径、查询字符串或片段。</param>
    /// <param name="token">可选的 Bearer 令牌原值。令牌轮换后重新构造客户端。</param>
    /// <exception cref="ArgumentException">节点列表为空，或包含不合法的根地址。</exception>
    public OrbitClient(HttpClient http, IEnumerable<Uri> endpoints, string? token = null)
    {
        _transport = new(http, endpoints, token);
        Services = new(_transport);
        Configs = new(_transport);
    }

    /// <summary>查询返回 JSON 的只读接口，例如首次注册前调用 /health 预选就绪节点。</summary>
    /// <param name="path">以单个 / 开头的路径，可附带已编码的查询字符串。</param>
    /// <param name="ct">覆盖所有节点尝试的取消令牌，调用方取消后立即停止切换。</param>
    /// <returns>响应正文的 JSON 根元素。</returns>
    /// <exception cref="ArgumentException">路径为空、指向其他主机或含有不允许的路径片段。</exception>
    /// <exception cref="OrbitException">服务端返回非成功状态码，无法继续切换节点。</exception>
    public Task<JsonElement> GetAsync(string path, CancellationToken ct = default) =>
        _transport.GetAsync<JsonElement>(path, ct);
}
