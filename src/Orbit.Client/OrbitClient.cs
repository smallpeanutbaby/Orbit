using System.Net;
using System.Net.Http.Headers;

namespace Orbit.Client;

/// <summary>
/// 同一 Orbit 集群的 HTTP 客户端。优先使用上次成功的节点，每次最多访问每个节点一次。
/// 仅 GET 和实例心跳 PUT 在临时网络错误、超时或 HTTP 502/503/504 时切换节点。
/// 成功表示 HTTP 2xx，调用方还应检查心跳响应中的业务码。
/// </summary>
/// <param name="http">由调用方管理的长生命周期客户端。请关闭自动重定向和额外重试，设置单次请求超时。</param>
/// <param name="endpoints">同一集群的受信任 HTTP(S) 根地址列表，不能含路径、凭据、查询或片段。</param>
/// <param name="token">可选 Bearer 令牌，仅设置在单次请求上。</param>
public sealed class OrbitClient(HttpClient http, IEnumerable<Uri> endpoints, string? token = null)
{
    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));
    private readonly Uri[] _nodes = Validate(endpoints);
    private readonly AuthenticationHeaderValue? _auth = string.IsNullOrEmpty(token)
        ? null : new AuthenticationHeaderValue("Bearer", token);
    private int _preferred;

    private static Uri[] Validate(IEnumerable<Uri> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var nodes = endpoints.Distinct().ToArray();
        if (nodes.Length == 0 || nodes.Any(uri => uri is null || !uri.IsAbsoluteUri ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0))
            throw new ArgumentException("请提供同一集群的 HTTP(S) 根地址。", nameof(endpoints));
        return nodes;
    }

    /// <summary>读取以单个 / 开头的路径，可附带已编码的查询字符串。返回原始响应正文。</summary>
    public Task<string> GetAsync(string path, CancellationToken ct = default) =>
        ExecuteAsync(HttpMethod.Get, path, [], ct);

    /// <summary>POST、PUT 使用表单，GET、DELETE 使用查询参数。非成功响应抛出 HttpRequestException。</summary>
    public Task<string> SendAsync(HttpMethod method, string path, IReadOnlyDictionary<string, string> fields,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(fields);
        if (method != HttpMethod.Get && method != HttpMethod.Post &&
            method != HttpMethod.Put && method != HttpMethod.Delete)
            throw new ArgumentException("仅支持 GET、POST、PUT 和 DELETE。", nameof(method));
        return ExecuteAsync(method, path, fields.ToArray(), ct);
    }

    private async Task<string> ExecuteAsync(HttpMethod method, string path,
        KeyValuePair<string, string>[] fields, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var route = path.Split('?', 2)[0];
        if (!route.StartsWith('/') || route.StartsWith("//", StringComparison.Ordinal) ||
            route.Contains('%') || route.Split('/').Any(p => p is "." or "..") ||
            path.Contains('\\') || path.Contains('#') || path.Any(char.IsControl))
            throw new ArgumentException("路径必须从单个 / 开始，禁止绝对地址、路径跳转和片段。", nameof(path));

        var form = method == HttpMethod.Post || method == HttpMethod.Put;
        if (!form && fields.Length > 0)
        {
            using var query = new FormUrlEncodedContent(fields);
            path += (path.Contains('?') ? "&" : "?") + await query.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        var canRetry = method == HttpMethod.Get ||
                       (method == HttpMethod.Put && route == "/nacos/v1/ns/instance/beat");
        var start = Volatile.Read(ref _preferred);
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var index = (start + attempt) % _nodes.Length;
            var node = _nodes[index];
            var target = new Uri(node, path);
            if (target.Scheme != node.Scheme || target.Authority != node.Authority || target.UserInfo.Length != 0)
                throw new ArgumentException("请求地址超出节点范围。", nameof(path));
            using var request = new HttpRequestMessage(method, target);
            request.Headers.Authorization = _auth;
            if (form) request.Content = new FormUrlEncodedContent(fields);
            try
            {
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                Volatile.Write(ref _preferred, index);
                return text;
            }
            catch (Exception ex) when (canRetry && attempt + 1 < _nodes.Length &&
                                       !ct.IsCancellationRequested && IsTransient(ex))
            {
                // 每次重新构建请求与表单，保留最后一个节点的异常。
            }
        }
    }

    private static bool IsTransient(Exception error) => error switch
    {
        OperationCanceledException or TimeoutException => true,
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout } => true,
        HttpRequestException { StatusCode: null } e => e.HttpRequestError is HttpRequestError.Unknown
            or HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded,
        _ => false
    };
}
