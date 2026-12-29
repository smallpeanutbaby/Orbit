using Orbit.Domain.Identity;

namespace Orbit.Application.Identity;

/// <summary>仅用于签发响应的临时对象。避免自动生成含令牌的字符串表示。</summary>
public sealed class IssuedCredential(Account account, string token)
{
    /// <summary>签发后的最新账号版本。</summary>
    public Account Account { get; } = account;

    /// <summary>仅本次响应可见，遗失时只能重新签发。</summary>
    public string Token { get; } = token;
}
