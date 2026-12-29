using System.Net;

namespace Orbit.Client;

/// <summary>Orbit 请求收到非成功响应。使用 StatusCode 判断冲突、权限和资源状态。</summary>
public sealed class OrbitException : HttpRequestException
{
    /// <summary>服务端返回的错误详情。非标准错误响应可能没有详情，避免未经检查直接写入日志。</summary>
    public string? Detail { get; }

    internal OrbitException(HttpStatusCode status, string? detail)
        : base($"Orbit HTTP {(int)status}", null, status) => Detail = detail;
}
