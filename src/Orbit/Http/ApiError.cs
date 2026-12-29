namespace Orbit.Http;

/// <summary>HTTP 协议错误，保留响应码和可直接返回给调用者的提示。</summary>
public sealed class ApiError(int status, string message) : Exception(message)
{
    /// <summary>交给统一异常处理的 HTTP 状态码。</summary>
    public int Status { get; } = status;
}
