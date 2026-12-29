using Orbit.Domain.Identity;

namespace Orbit.Security;

/// <summary>由部署令牌或个人、服务凭据解析出的请求身份。票据只保存用户名和代次。</summary>
internal sealed record AuthenticatedAccount(string Username, Permissions Permissions, string Version)
{
    /// <summary>从动态账号建立受限身份，拒绝无效或空的授权。</summary>
    public static AuthenticatedAccount? From(Account? account) => account is null ? null :
        new(account.Username, Permissions.Scoped(account.Grants), account.Version);
}
