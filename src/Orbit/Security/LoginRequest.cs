namespace Orbit.Security;

/// <summary>浏览器登录使用的短期请求对象，禁止将登录口令作为响应或日志输出。</summary>
internal sealed class LoginRequest
{
    public required string Username { get; init; }
    public required string Password { get; init; }
}
