namespace Orbit.Http;

/// <summary>HTTP 协议错误，保留错误码和可直接返回给调用者的提示。</summary>
public sealed class ApiError(ApiErrorCode code, string message) : Exception(message)
{
    /// <summary>交给统一异常处理的错误码，同时决定响应状态。</summary>
    public ApiErrorCode Code { get; } = code;
}
