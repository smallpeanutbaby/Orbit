using System.Net;

namespace Orbit.Client;

/// <summary>Orbit 请求收到非成功响应。使用 Code 判断具体原因，没有错误码时按 StatusCode 处理。</summary>
public sealed class OrbitException : HttpRequestException
{
    /// <summary>
    /// 稳定的错误码，取值见 <see cref="OrbitErrorCodes"/>。旧版服务端、代理返回的错误，
    /// 以及订阅遇到的临时故障没有错误码。
    /// </summary>
    public string? Code { get; }

    /// <summary>服务端返回的错误详情。非标准错误响应可能没有详情，避免未经检查直接写入日志。</summary>
    public string? Detail { get; }

    internal OrbitException(HttpStatusCode status, string? code, string? detail)
        : base(code is null ? $"Orbit HTTP {(int)status}" : $"Orbit HTTP {(int)status} {code}", null, status) =>
        (Code, Detail) = (code, detail);
}
