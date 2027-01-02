namespace Orbit.Http;

/// <summary>认证、来源和传输环节的错误码，每个固定对应一个状态码。业务失败使用领域层的 <see cref="ErrorCode"/>。</summary>
public sealed class ApiErrorCode
{
    /// <summary>服务端已关闭认证，无须登录。</summary>
    public static readonly ApiErrorCode AuthenticationDisabled = new("authentication_disabled", 400);

    /// <summary>缺少有效凭据，或会话已失效。</summary>
    public static readonly ApiErrorCode AuthenticationRequired = new("authentication_required", 401);

    /// <summary>登录用户名或密码不正确。</summary>
    public static readonly ApiErrorCode InvalidCredentials = new("invalid_credentials", 401);

    /// <summary>账号没有目标资源的相应权限。</summary>
    public static readonly ApiErrorCode PermissionDenied = new("permission_denied", 403);

    /// <summary>操作只对管理员开放。</summary>
    public static readonly ApiErrorCode AdminRequired = new("admin_required", 403);

    /// <summary>服务端只接受本机请求。</summary>
    public static readonly ApiErrorCode LocalAccessOnly = new("local_access_only", 403);

    /// <summary>请求来自其他站点，或浏览器写请求缺少控制台标识。</summary>
    public static readonly ApiErrorCode CrossSiteRequest = new("cross_site_request", 403);

    /// <summary>浏览器与服务端看到的协议不同，通常是 HTTPS 代理尚未登记。</summary>
    public static readonly ApiErrorCode ProxyNotTrusted = new("proxy_not_trusted", 403);

    /// <summary>请求地址不对应任何接口。</summary>
    public static readonly ApiErrorCode EndpointNotFound = new("endpoint_not_found", 404);

    /// <summary>接口不支持此请求方法。</summary>
    public static readonly ApiErrorCode MethodNotAllowed = new("method_not_allowed", 405);

    /// <summary>请求正文未能及时传完。</summary>
    public static readonly ApiErrorCode RequestTimeout = new("request_timeout", 408);

    /// <summary>请求正文超过服务端上限。</summary>
    public static readonly ApiErrorCode RequestTooLarge = new("request_too_large", 413);

    /// <summary>请求正文不是 JSON。</summary>
    public static readonly ApiErrorCode UnsupportedMediaType = new("unsupported_media_type", 415);

    /// <summary>登录请求过于频繁，或节点的请求和长连接超出流量上限。</summary>
    public static readonly ApiErrorCode RateLimited = new("rate_limited", 429);

    /// <summary>未预期的服务端错误。</summary>
    public static readonly ApiErrorCode InternalError = new("internal_error", 500);

    /// <summary>节点尚未加入集群，或正在迁出连接准备停止。</summary>
    public static readonly ApiErrorCode NodeNotReady = new("node_not_ready", 503);

    /// <summary>数据库暂时不可用。</summary>
    public static readonly ApiErrorCode StorageUnavailable = new("storage_unavailable", 503);

    private ApiErrorCode(string name, int status) => (Name, Status) = (name, status);

    /// <summary>响应中的 code 字段。</summary>
    public string Name { get; }

    /// <summary>对应的 HTTP 状态码。</summary>
    public int Status { get; }

    /// <summary>为框架直接产生的错误状态选择错误码。</summary>
    internal static string ForStatus(int status) => status switch
    {
        401 => AuthenticationRequired.Name,
        403 => PermissionDenied.Name,
        404 => EndpointNotFound.Name,
        405 => MethodNotAllowed.Name,
        408 => RequestTimeout.Name,
        413 => RequestTooLarge.Name,
        415 => UnsupportedMediaType.Name,
        429 => RateLimited.Name,
        503 => NodeNotReady.Name,
        >= 500 => InternalError.Name,
        _ => ErrorCode.InvalidRequest.Name
    };
}
